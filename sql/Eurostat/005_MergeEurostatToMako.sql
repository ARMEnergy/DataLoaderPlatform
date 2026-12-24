USE [Mako];
GO

-- =====================================================================================
-- Eurostat H3 - Mako: DLP.merge_eurostat (design §9.2, §9.3, §9.4, P6 with refinements
-- P6a composite-key batching, P6b the label touch and P6c skipping rows already merged)
--
-- WHERE IT RUNS    ARMH-OPSDB01 / Mako. 🔒 PROD write: owner only.
-- NUMBERING        Numbered after 004 to sit with this loader's scripts, but NOT run with 001-004:
--                  it runs at the cutover, after the Mako hotfixes it depends on (ORDER below).
-- ORDER (§10)      Step 7, AFTER H1 and H2: CREATE PROCEDURE fails on a column an existing
--                  table lacks, and the code / flag / DLP columns exist only after them.
--                  Then H4. The core.AdditionalProcesses row (registered Enabled = 0 by
--                  sql/Core/hotfixes/2026-12-16_AddEurostat.sql) is enabled at the switch
--                  (step 8), after the manual catch-up below has printed "caught up".
-- WHAT IT CHANGES  CREATE OR ALTER PROCEDURE DLP.merge_eurostat. Nothing else.
--
-- HOW IT RUNS  Called with no arguments by core.usp_RunAdditionalProcesses after every
--   Eurostat run (ProcessText = the bare name 'Mako.DLP.merge_eurostat'). A session applock
--   'DLP.merge_eurostat' (timeout 0) makes a second caller PRINT and skip.
--   Parts, smallest first so they never wait behind a large catch-up:
--     nrg_chdd_m -> nrg_cb_gasm -> nrg_cb_pem -> nrg_ti_gasm -> nrg_te_gasm.
--   Per part:
--     @lo   = MAX(dlp_last_update) - @LookbackMinutes   (index seek; NULL -> 1900-01-01)
--     @upTo = MAX(arm.ModifiedAtUtc), fixed at the start, so the loop never chases new writes
--     cursor = (@lo, '', '', '', '', '', 0001-01-01); then, while time is left:
--       the next @BatchRows arm rows in (ModifiedAtUtc, natural key) order AFTER the cursor,
--       up to @upTo (P6a: a tie group larger than @BatchRows - a first load stamps ~2.66M ti
--       rows with one instant - is split by key instead of riding along whole), that the MERGE
--       would act on (P6c, below). The keyset predicate is "ModifiedAtUtc >= cursor AND
--       (ModifiedAtUtc > cursor OR key > cursor key)", the key comparison written out column by
--       column; IX_<ds>_ModifiedAtUtc carries the clustered key, so it is read in exactly this
--       order;
--       label guard: a LIVE source row whose code has no label stops the part (the other
--       parts still run) and the proc THROWs 51695 at the end - a NULL label never reaches
--       Mako (cb_gasm's label columns are NOT NULL there anyway);
--       one transaction: MERGE (below), conduit.usp_Log_Loader_Results 'Eurostat', COMMIT;
--       the cursor moves to the batch's last row. A batch shorter than @BatchRows ends the part.
--     P6c (2026-12-21): the batch takes only rows the MERGE acts on. Each arm row's Mako twin is
--     read with one seek (OUTER APPLY ... WITH (FORCESEEK (UX_<table>_NaturalKey ...)), so it
--     can never become a scan of Mako); a live row is taken when Mako lacks it or holds it with
--     no or an older stamp, a tombstone when Mako still holds the row - exactly the MERGE's WHEN
--     clauses, so the result is unchanged by construction (no reliance on stamp order). Without
--     it, every call restarted at @lo and re-merged the whole tie behind the watermark as no-op
--     batches: ~2.66M ti + ~2.48M te rows share one stamp each, that took longer than the 900 s
--     budget, and the 2026-12-21 catch-up stalled at 2,100,000 of 2,475,592 te rows with every
--     call reporting "not caught up". The re-read window is still scanned each call (a seek and
--     two lookups per row), never merged. Since the label guard reads only the batch, a code
--     with no label now stops a part only when that row needs writing.
--   MERGE ON (TimeYear, TimeMonth, FreqCode, <codes>) - UX_<table>_NaturalKey (H1, H2):
--     MATCHED, arm tombstone (IsDeleted = 1)                         -> DELETE   (§9.4)
--     MATCHED, live, dlp_last_update NULL or < arm ModifiedAtUtc -> UPDATE every mapped
--          column, labels and flags included; dlp_last_update = ModifiedAtUtc,
--          update_timestamp = RecordDate = now, API_Log_Id = NULL, IsDLP = 1
--     NOT MATCHED, live                                              -> INSERT
--   arm stamps a row only on a change, a tombstone, a revive or a label touch (P6b: a rename
--   re-stamps every live row with that code, so the rename reaches Mako in place). Both stamps
--   are DATETIME2(3) (§13a), so the comparison is exact. A legacy-written row (conduit NULL) is
--   stamped once by the catch-up even when identical.
--
-- COLUMN MAPPING (§9.1): labels = Eurostat.arm.DimensionCode.LabelEn for (dataset, dimension,
--   code); TimeYear / TimeMonth = YEAR / MONTH(Period); Value = CAST(ObsValue AS FLOAT), NULL
--   for a status-only cell (E2; the views filter it, H4); codes into <Dim>Code; ObsFlag,
--   ConfStatus as published; RecordDate = the time written (server-local), API_Log_Id NULL.
--
-- BUDGET  @MaxSeconds 900 is half of the 1800 s chain budget (Eurostat's only step). The
--   switch catch-up (~5.5M arm rows) is a MANUAL run by the owner (§10 step 8, E9), repeated
--   until it prints "caught up":
--       EXEC Mako.DLP.merge_eurostat @MaxSeconds = 7200;
--   While it holds the applock the scheduled step skips. One conduit.Loader_Log row per batch.
--   A 100k-row batch may escalate to a table lock on ti/te during the catch-up.
-- ERRORS  51695 = a part stopped on a code with no label (other parts completed); anything
--   else is re-thrown as raised. Either surfaces as ADDPROC_FAILED; the loader's run stays a
--   success (§9.2).
-- @CaughtUp  Optional, LAST parameter, BIT = NULL OUTPUT (added 2026-12-18 for the switch
--   script hotfixes/2026-12-18_MakoEurostatSwitchDlpOn.sql, which loops on it):
--     1    = the proc caught up (exactly where it PRINTs "caught up");
--     0    = it stopped with work left (the @MaxSeconds budget ran out, or a part stopped);
--     NULL = it did nothing, because another session holds the applock (it is reset to
--            NULL on entry, so a value passed in never survives a skip).
--   An error (51695 included) is still THROWn, so OUTPUT is not returned then. Callers passing
--   no parameters (core.AdditionalProcesses runs the bare name) behave exactly as before.
-- REVERT  Disable the step first (core.AdditionalProcesses.Enabled = 0), then
--         DROP PROCEDURE DLP.merge_eurostat; (a new object: no earlier definition exists).
--         To undo only P6c, re-run this file as of the commit before 2026-12-21 (git history);
--         possible only until DropLegacy, after which the preconditions above refuse.
-- =====================================================================================

SET NOCOUNT ON;
GO

-- -------------------------------------------------------------------------------------
-- Preconditions.
-- -------------------------------------------------------------------------------------
DECLARE @Problems NVARCHAR(4000) = N'',
        @Bad      NVARCHAR(MAX),
        @BadCount INT;

DECLARE @Need TABLE (TableName NVARCHAR(128) NOT NULL, ColumnName SYSNAME NOT NULL, IsCode BIT NOT NULL);

INSERT INTO @Need (TableName, ColumnName, IsCode)
    SELECT t.TableName, n.ColumnName, n.IsCode
        FROM (
            VALUES (N'ESTAT.nrg_chdd_m'), (N'ESTAT.nrg_cb_gasm'), (N'ESTAT.nrg_cb_pem'), (N'ESTAT.nrg_ti_gasm'), (N'ESTAT.nrg_te_gasm')
        ) AS t (TableName)
            CROSS JOIN (
                VALUES (N'FreqCode', 1), (N'UnitCode', 1), (N'GeoCode', 1), (N'ObsFlag', 0), (N'ConfStatus', 0),
                       (N'dlp_last_update', 0), (N'update_timestamp', 0), (N'IsDLP', 0)
            ) AS n (ColumnName, IsCode);

INSERT INTO @Need (TableName, ColumnName, IsCode)
    VALUES (N'ESTAT.nrg_chdd_m',  N'IndicNrgCode', 1),
           (N'ESTAT.nrg_cb_gasm', N'NrgBalCode',   1),
           (N'ESTAT.nrg_cb_gasm', N'SiecCode',     1),
           (N'ESTAT.nrg_cb_pem',  N'SiecCode',     1),
           (N'ESTAT.nrg_ti_gasm', N'SiecCode',     1),
           (N'ESTAT.nrg_ti_gasm', N'PartnerCode',  1),
           (N'ESTAT.nrg_te_gasm', N'SiecCode',     1),
           (N'ESTAT.nrg_te_gasm', N'PartnerCode',  1);

SELECT @Bad = STRING_AGG(CAST(CONCAT(n.TableName, N'.', n.ColumnName) AS NVARCHAR(MAX)), N', ')
    FROM @Need AS n
        LEFT JOIN sys.columns AS c
            ON  c.object_id = OBJECT_ID(n.TableName)
            AND c.name = n.ColumnName
    WHERE c.column_id IS NULL
       OR (n.IsCode = 1 AND c.is_nullable = 1)
       OR (n.ColumnName = N'dlp_last_update' AND (TYPE_NAME(c.user_type_id) <> N'datetime2' OR c.scale <> 3));

IF (@Bad IS NOT NULL)
    BEGIN
        SET @Problems += CONCAT(N' Missing, nullable-code or wrongly typed columns (run H1 and H2 first): ', LEFT(@Bad, 800), N'.');
    END

IF ((
        SELECT COUNT(*)
            FROM sys.indexes AS i
            WHERE i.is_unique = 1
              AND ((i.object_id = OBJECT_ID(N'ESTAT.nrg_chdd_m') AND i.name = N'UX_nrg_chdd_m_NaturalKey')
                OR (i.object_id = OBJECT_ID(N'ESTAT.nrg_cb_gasm') AND i.name = N'UX_nrg_cb_gasm_NaturalKey')
                OR (i.object_id = OBJECT_ID(N'ESTAT.nrg_cb_pem') AND i.name = N'UX_nrg_cb_pem_NaturalKey')
                OR (i.object_id = OBJECT_ID(N'ESTAT.nrg_ti_gasm') AND i.name = N'UX_nrg_ti_gasm_NaturalKey')
                OR (i.object_id = OBJECT_ID(N'ESTAT.nrg_te_gasm') AND i.name = N'UX_nrg_te_gasm_NaturalKey'))
    ) <> 5)
    BEGIN
        SET @Problems += N' Not every table carries UX_<table>_NaturalKey (run H1 and H2 first).';
    END

IF (OBJECT_ID(N'ESTAT.nrg_chdd_m_Legacy', N'U') IS NULL)
    BEGIN
        SET @Problems += N' ESTAT.nrg_chdd_m has not been rebuilt (run H2 first).';
    END

IF (COLUMNPROPERTY(OBJECT_ID(N'ESTAT.nrg_cb_gasm'), N'Value', 'AllowsNull') = 0)
    BEGIN
        SET @Problems += N' ESTAT.nrg_cb_gasm.Value is still NOT NULL (run H1 first; status-only cells need NULL).';
    END

IF (DB_ID(N'Eurostat') IS NULL
    OR OBJECT_ID(N'Eurostat.arm.nrg_chdd_m', N'U') IS NULL
    OR OBJECT_ID(N'Eurostat.arm.nrg_cb_gasm', N'U') IS NULL
    OR OBJECT_ID(N'Eurostat.arm.nrg_cb_pem', N'U') IS NULL
    OR OBJECT_ID(N'Eurostat.arm.nrg_ti_gasm', N'U') IS NULL
    OR OBJECT_ID(N'Eurostat.arm.nrg_te_gasm', N'U') IS NULL
    OR OBJECT_ID(N'Eurostat.arm.DimensionCode', N'U') IS NULL)
    BEGIN
        SET @Problems += N' Database Eurostat or its arm tables are missing (run sql/Eurostat/001-003).';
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
        VALUES (N'ESTAT.nrg_cb_gasm', N'H1: hotfixes/2026-12-16_MakoEurostatTables.sql'),
               (N'ESTAT.nrg_ti_gasm', N'H1: hotfixes/2026-12-16_MakoEurostatTables.sql'),
               (N'ESTAT.nrg_te_gasm', N'H1: hotfixes/2026-12-16_MakoEurostatTables.sql'),
               (N'ESTAT.nrg_cb_pem',  N'H1: hotfixes/2026-12-16_MakoEurostatTables.sql'),
               (N'ESTAT.nrg_chdd_m',  N'H2: hotfixes/2026-12-16_MakoEurostatChddRebuild.sql')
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
        RAISERROR(N'H3 refused, nothing changed. This script runs at the switch, after its Mako hotfixes, not with 001-004. Any ''Invalid column name'' errors that follow are SQL Server compiling the skipped procedure; it is NOT created. Problems:%s', 16, 1, @Problems);
        SET NOEXEC ON;
    END
GO

CREATE OR ALTER PROCEDURE DLP.merge_eurostat
    @BatchRows       INT = 100000,   -- arm rows per transaction (a tie group is split by key, P6a)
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

    DECLARE @now        DATETIME       = CURRENT_TIMESTAMP,
            @started    DATETIME2(3)   = SYSUTCDATETIME(),
            @LoaderName VARCHAR(150)   = 'Eurostat',
            @TableName  VARCHAR(150),
            @lo         DATETIME2(3),
            @upTo       DATETIME2(3),
            @cM         DATETIME2(3),
            @c1         VARCHAR(20),
            @c2         VARCHAR(20),
            @c3         VARCHAR(20),
            @c4         VARCHAR(20),
            @c5         VARCHAR(20),
            @cP         DATE,
            @n          INT,
            @PartDone   BIT,
            @lock       INT,
            @Batches    INT            = 0,
            @Pending    BIT            = 0,
            @Bad        NVARCHAR(200),
            @Errors     NVARCHAR(2000) = N'',
            @Msg        NVARCHAR(2048);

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

    -- One batch's keys, in cursor order. K5 is '' for the four-dimension datasets.
    CREATE TABLE #b
    (
        ModifiedAtUtc DATETIME2(3) NOT NULL,
        K1            VARCHAR(20)  COLLATE DATABASE_DEFAULT NOT NULL,
        K2            VARCHAR(20)  COLLATE DATABASE_DEFAULT NOT NULL,
        K3            VARCHAR(20)  COLLATE DATABASE_DEFAULT NOT NULL,
        K4            VARCHAR(20)  COLLATE DATABASE_DEFAULT NOT NULL,
        K5            VARCHAR(20)  COLLATE DATABASE_DEFAULT NOT NULL,
        Period        DATE         NOT NULL,
        PRIMARY KEY (K1, K2, K3, K4, K5, Period)
    );

    -- One run at a time; a second caller skips (the run holding the lock does the same work).
    -- Session-owned, so it spans the per-batch transactions below.
    EXEC @lock = sp_getapplock @Resource = N'DLP.merge_eurostat', @LockMode = 'Exclusive',
                               @LockOwner = 'Session', @LockTimeout = 0;

    IF (@lock < 0)
        BEGIN
            PRINT 'DLP.merge_eurostat is already running in another session; skipped.';
            RETURN;
        END

    BEGIN TRY

    -- =================================================================================
    -- Part 1: nrg_chdd_m (keys freq, unit, indic_nrg, geo)
    -- =================================================================================
    SET @TableName = 'ESTAT.nrg_chdd_m';
    SET @lo = NULL;
    SET @upTo = NULL;

    SELECT @lo = DATEADD(MINUTE, -@LookbackMinutes, MAX(m.dlp_last_update))
        FROM ESTAT.nrg_chdd_m AS m;

    IF (@lo IS NULL)
        BEGIN
            SET @lo = '1900-01-01';
        END

    SELECT @upTo = MAX(a.ModifiedAtUtc)
        FROM Eurostat.arm.nrg_chdd_m AS a;

    SET @cM = @lo;
    SET @c1 = '';
    SET @c2 = '';
    SET @c3 = '';
    SET @c4 = '';
    SET @c5 = '';
    SET @cP = '0001-01-01';
    SET @PartDone = CASE WHEN @upTo IS NULL THEN 1 ELSE 0 END;

    WHILE (@PartDone = 0 AND DATEDIFF(SECOND, @started, SYSUTCDATETIME()) < @MaxSeconds)
        BEGIN
            TRUNCATE TABLE #b;

            INSERT INTO #b (ModifiedAtUtc, K1, K2, K3, K4, K5, Period)
                SELECT TOP (@BatchRows) a.ModifiedAtUtc, a.Freq, a.Unit, a.IndicNrg, a.Geo, '', a.Period
                    FROM Eurostat.arm.nrg_chdd_m AS a
                        -- P6c: Mako's twin of this arm row, if any: one seek on its merge key.
                        OUTER APPLY (
                            SELECT TOP (1) CAST(1 AS BIT) AS Found,
                                   m.dlp_last_update AS Stamp
                                FROM ESTAT.nrg_chdd_m AS m WITH (FORCESEEK (UX_nrg_chdd_m_NaturalKey (TimeYear, TimeMonth, FreqCode, UnitCode, IndicNrgCode, GeoCode)))
                                WHERE m.TimeYear = YEAR(a.Period)
                                  AND m.TimeMonth = MONTH(a.Period)
                                  AND m.FreqCode = a.Freq
                                  AND m.UnitCode = a.Unit
                                  AND m.IndicNrgCode = a.IndicNrg
                                  AND m.GeoCode = a.Geo
                        ) AS tw
                    WHERE a.ModifiedAtUtc >= @cM
                      AND a.ModifiedAtUtc <= @upTo
                      AND (   a.ModifiedAtUtc > @cM
                           OR a.Freq > @c1
                           OR (a.Freq = @c1 AND a.Unit > @c2)
                           OR (a.Freq = @c1 AND a.Unit = @c2 AND a.IndicNrg > @c3)
                           OR (a.Freq = @c1 AND a.Unit = @c2 AND a.IndicNrg = @c3 AND a.Geo > @c4)
                           OR (a.Freq = @c1 AND a.Unit = @c2 AND a.IndicNrg = @c3 AND a.Geo = @c4 AND a.Period > @cP))
                      -- P6c: only rows the MERGE acts on (see the header): a live row Mako lacks or holds with
                      -- no or an older stamp, a tombstone whose row Mako still holds.
                      AND (   (a.IsDeleted = 0 AND (tw.Stamp IS NULL OR tw.Stamp < a.ModifiedAtUtc))
                           OR (a.IsDeleted = 1 AND tw.Found = 1))
                    ORDER BY a.ModifiedAtUtc, a.Freq, a.Unit, a.IndicNrg, a.Geo, a.Period;

            SET @n = @@ROWCOUNT;

            IF (@n = 0)
                BEGIN
                    SET @PartDone = 1;
                    BREAK;
                END

            SET @Bad = NULL;

            SELECT TOP (1) @Bad = CONCAT(a.Freq, N'.', a.Unit, N'.', a.IndicNrg, N'.', a.Geo, N' ', CONVERT(CHAR(7), a.Period, 23))
                FROM #b AS b
                    JOIN Eurostat.arm.nrg_chdd_m AS a
                        ON  a.Freq = b.K1
                        AND a.Unit = b.K2
                        AND a.IndicNrg = b.K3
                        AND a.Geo = b.K4
                        AND a.Period = b.Period
                    LEFT JOIN Eurostat.arm.DimensionCode AS l1
                        ON  l1.DatasetCode = 'nrg_chdd_m'
                        AND l1.DimensionId = 'freq'
                        AND l1.Code = a.Freq
                    LEFT JOIN Eurostat.arm.DimensionCode AS l2
                        ON  l2.DatasetCode = 'nrg_chdd_m'
                        AND l2.DimensionId = 'unit'
                        AND l2.Code = a.Unit
                    LEFT JOIN Eurostat.arm.DimensionCode AS l3
                        ON  l3.DatasetCode = 'nrg_chdd_m'
                        AND l3.DimensionId = 'indic_nrg'
                        AND l3.Code = a.IndicNrg
                    LEFT JOIN Eurostat.arm.DimensionCode AS l4
                        ON  l4.DatasetCode = 'nrg_chdd_m'
                        AND l4.DimensionId = 'geo'
                        AND l4.Code = a.Geo
                WHERE a.IsDeleted = 0
                  AND (l1.LabelEn IS NULL OR l2.LabelEn IS NULL OR l3.LabelEn IS NULL OR l4.LabelEn IS NULL);

            IF (@Bad IS NOT NULL)
                BEGIN
                    SET @Errors += CONCAT(N' ', @TableName, N': a live arm row has a code with no label (', @Bad, N'); the part stopped before that batch.');
                    BREAK;
                END

            DELETE FROM @MergeResults;
            SET @now = CURRENT_TIMESTAMP;

            BEGIN TRANSACTION;

            WITH src AS (
                SELECT YEAR(a.Period) AS TimeYear,
                       MONTH(a.Period) AS TimeMonth,
                       a.Freq,
                       a.Unit,
                       a.IndicNrg,
                       a.Geo,
                       l1.LabelEn AS TimeFrequency,
                       l2.LabelEn AS UnitOfMeasure,
                       l3.LabelEn AS EnergyIndicator,
                       l4.LabelEn AS GeopiliticalEntity,
                       CAST(a.ObsValue AS FLOAT) AS Value,
                       a.ObsFlag,
                       a.ConfStatus,
                       a.IsDeleted,
                       a.ModifiedAtUtc
                    FROM #b AS b
                        JOIN Eurostat.arm.nrg_chdd_m AS a
                            ON  a.Freq = b.K1
                            AND a.Unit = b.K2
                            AND a.IndicNrg = b.K3
                            AND a.Geo = b.K4
                            AND a.Period = b.Period
                        LEFT JOIN Eurostat.arm.DimensionCode AS l1
                            ON  l1.DatasetCode = 'nrg_chdd_m'
                            AND l1.DimensionId = 'freq'
                            AND l1.Code = a.Freq
                        LEFT JOIN Eurostat.arm.DimensionCode AS l2
                            ON  l2.DatasetCode = 'nrg_chdd_m'
                            AND l2.DimensionId = 'unit'
                            AND l2.Code = a.Unit
                        LEFT JOIN Eurostat.arm.DimensionCode AS l3
                            ON  l3.DatasetCode = 'nrg_chdd_m'
                            AND l3.DimensionId = 'indic_nrg'
                            AND l3.Code = a.IndicNrg
                        LEFT JOIN Eurostat.arm.DimensionCode AS l4
                            ON  l4.DatasetCode = 'nrg_chdd_m'
                            AND l4.DimensionId = 'geo'
                            AND l4.Code = a.Geo
            )
            MERGE INTO ESTAT.nrg_chdd_m AS dst
            USING src
                ON  dst.TimeYear = src.TimeYear
                AND dst.TimeMonth = src.TimeMonth
                AND dst.FreqCode = src.Freq
                AND dst.UnitCode = src.Unit
                AND dst.IndicNrgCode = src.IndicNrg
                AND dst.GeoCode = src.Geo
            WHEN MATCHED AND src.IsDeleted = 1 THEN
                DELETE
            WHEN MATCHED AND src.IsDeleted = 0
                         AND (dst.dlp_last_update IS NULL OR dst.dlp_last_update < src.ModifiedAtUtc) THEN
                UPDATE SET
                    dst.RecordDate = @now,
                    dst.API_Log_Id = NULL,
                    dst.TimeFrequency = src.TimeFrequency,
                    dst.UnitOfMeasure = src.UnitOfMeasure,
                    dst.EnergyIndicator = src.EnergyIndicator,
                    dst.GeopiliticalEntity = src.GeopiliticalEntity,
                    dst.Value = src.Value,
                    dst.ObsFlag = src.ObsFlag,
                    dst.ConfStatus = src.ConfStatus,
                    dst.dlp_last_update = src.ModifiedAtUtc,
                    dst.update_timestamp = @now,
                    dst.IsDLP = 1
            WHEN NOT MATCHED BY TARGET AND src.IsDeleted = 0 THEN
                INSERT (RecordDate, API_Log_Id, TimeFrequency, UnitOfMeasure, EnergyIndicator, GeopiliticalEntity, TimeYear, TimeMonth, Value,
                        FreqCode, UnitCode, IndicNrgCode, GeoCode, ObsFlag, ConfStatus, dlp_last_update, update_timestamp, IsDLP)
                VALUES (@now, NULL, src.TimeFrequency, src.UnitOfMeasure, src.EnergyIndicator, src.GeopiliticalEntity, src.TimeYear, src.TimeMonth, src.Value,
                        src.Freq, src.Unit, src.IndicNrg, src.Geo, src.ObsFlag, src.ConfStatus, src.ModifiedAtUtc, @now, 1)
            OUTPUT $action INTO @MergeResults (Action);

            EXEC conduit.usp_Log_Loader_Results @LoaderName, @TableName, @MergeResults;

            COMMIT TRANSACTION;

            SELECT TOP (1) @cM = b.ModifiedAtUtc,
                           @c1 = b.K1,
                           @c2 = b.K2,
                           @c3 = b.K3,
                           @c4 = b.K4,
                           @c5 = b.K5,
                           @cP = b.Period
                FROM #b AS b
                ORDER BY b.ModifiedAtUtc DESC, b.K1 DESC, b.K2 DESC, b.K3 DESC, b.K4 DESC, b.K5 DESC, b.Period DESC;

            SET @Batches += 1;

            IF (@n < @BatchRows)
                BEGIN
                    SET @PartDone = 1;
                END
        END

    IF (@PartDone = 0)
        BEGIN
            SET @Pending = 1;
        END

    -- =================================================================================
    -- Part 2: nrg_cb_gasm (keys freq, nrg_bal, siec, unit, geo)
    -- =================================================================================
    SET @TableName = 'ESTAT.nrg_cb_gasm';
    SET @lo = NULL;
    SET @upTo = NULL;

    SELECT @lo = DATEADD(MINUTE, -@LookbackMinutes, MAX(m.dlp_last_update))
        FROM ESTAT.nrg_cb_gasm AS m;

    IF (@lo IS NULL)
        BEGIN
            SET @lo = '1900-01-01';
        END

    SELECT @upTo = MAX(a.ModifiedAtUtc)
        FROM Eurostat.arm.nrg_cb_gasm AS a;

    SET @cM = @lo;
    SET @c1 = '';
    SET @c2 = '';
    SET @c3 = '';
    SET @c4 = '';
    SET @c5 = '';
    SET @cP = '0001-01-01';
    SET @PartDone = CASE WHEN @upTo IS NULL THEN 1 ELSE 0 END;

    WHILE (@PartDone = 0 AND DATEDIFF(SECOND, @started, SYSUTCDATETIME()) < @MaxSeconds)
        BEGIN
            TRUNCATE TABLE #b;

            INSERT INTO #b (ModifiedAtUtc, K1, K2, K3, K4, K5, Period)
                SELECT TOP (@BatchRows) a.ModifiedAtUtc, a.Freq, a.NrgBal, a.Siec, a.Unit, a.Geo, a.Period
                    FROM Eurostat.arm.nrg_cb_gasm AS a
                        -- P6c: Mako's twin of this arm row, if any: one seek on its merge key.
                        OUTER APPLY (
                            SELECT TOP (1) CAST(1 AS BIT) AS Found,
                                   m.dlp_last_update AS Stamp
                                FROM ESTAT.nrg_cb_gasm AS m WITH (FORCESEEK (UX_nrg_cb_gasm_NaturalKey (TimeYear, TimeMonth, FreqCode, NrgBalCode, SiecCode, UnitCode, GeoCode)))
                                WHERE m.TimeYear = YEAR(a.Period)
                                  AND m.TimeMonth = MONTH(a.Period)
                                  AND m.FreqCode = a.Freq
                                  AND m.NrgBalCode = a.NrgBal
                                  AND m.SiecCode = a.Siec
                                  AND m.UnitCode = a.Unit
                                  AND m.GeoCode = a.Geo
                        ) AS tw
                    WHERE a.ModifiedAtUtc >= @cM
                      AND a.ModifiedAtUtc <= @upTo
                      AND (   a.ModifiedAtUtc > @cM
                           OR a.Freq > @c1
                           OR (a.Freq = @c1 AND a.NrgBal > @c2)
                           OR (a.Freq = @c1 AND a.NrgBal = @c2 AND a.Siec > @c3)
                           OR (a.Freq = @c1 AND a.NrgBal = @c2 AND a.Siec = @c3 AND a.Unit > @c4)
                           OR (a.Freq = @c1 AND a.NrgBal = @c2 AND a.Siec = @c3 AND a.Unit = @c4 AND a.Geo > @c5)
                           OR (a.Freq = @c1 AND a.NrgBal = @c2 AND a.Siec = @c3 AND a.Unit = @c4 AND a.Geo = @c5 AND a.Period > @cP))
                      -- P6c: only rows the MERGE acts on (see the header): a live row Mako lacks or holds with
                      -- no or an older stamp, a tombstone whose row Mako still holds.
                      AND (   (a.IsDeleted = 0 AND (tw.Stamp IS NULL OR tw.Stamp < a.ModifiedAtUtc))
                           OR (a.IsDeleted = 1 AND tw.Found = 1))
                    ORDER BY a.ModifiedAtUtc, a.Freq, a.NrgBal, a.Siec, a.Unit, a.Geo, a.Period;

            SET @n = @@ROWCOUNT;

            IF (@n = 0)
                BEGIN
                    SET @PartDone = 1;
                    BREAK;
                END

            SET @Bad = NULL;

            SELECT TOP (1) @Bad = CONCAT(a.Freq, N'.', a.NrgBal, N'.', a.Siec, N'.', a.Unit, N'.', a.Geo, N' ', CONVERT(CHAR(7), a.Period, 23))
                FROM #b AS b
                    JOIN Eurostat.arm.nrg_cb_gasm AS a
                        ON  a.Freq = b.K1
                        AND a.NrgBal = b.K2
                        AND a.Siec = b.K3
                        AND a.Unit = b.K4
                        AND a.Geo = b.K5
                        AND a.Period = b.Period
                    LEFT JOIN Eurostat.arm.DimensionCode AS l1
                        ON  l1.DatasetCode = 'nrg_cb_gasm'
                        AND l1.DimensionId = 'freq'
                        AND l1.Code = a.Freq
                    LEFT JOIN Eurostat.arm.DimensionCode AS l2
                        ON  l2.DatasetCode = 'nrg_cb_gasm'
                        AND l2.DimensionId = 'nrg_bal'
                        AND l2.Code = a.NrgBal
                    LEFT JOIN Eurostat.arm.DimensionCode AS l3
                        ON  l3.DatasetCode = 'nrg_cb_gasm'
                        AND l3.DimensionId = 'siec'
                        AND l3.Code = a.Siec
                    LEFT JOIN Eurostat.arm.DimensionCode AS l4
                        ON  l4.DatasetCode = 'nrg_cb_gasm'
                        AND l4.DimensionId = 'unit'
                        AND l4.Code = a.Unit
                    LEFT JOIN Eurostat.arm.DimensionCode AS l5
                        ON  l5.DatasetCode = 'nrg_cb_gasm'
                        AND l5.DimensionId = 'geo'
                        AND l5.Code = a.Geo
                WHERE a.IsDeleted = 0
                  AND (l1.LabelEn IS NULL OR l2.LabelEn IS NULL OR l3.LabelEn IS NULL OR l4.LabelEn IS NULL OR l5.LabelEn IS NULL);

            IF (@Bad IS NOT NULL)
                BEGIN
                    SET @Errors += CONCAT(N' ', @TableName, N': a live arm row has a code with no label (', @Bad, N'); the part stopped before that batch.');
                    BREAK;
                END

            DELETE FROM @MergeResults;
            SET @now = CURRENT_TIMESTAMP;

            BEGIN TRANSACTION;

            WITH src AS (
                SELECT YEAR(a.Period) AS TimeYear,
                       MONTH(a.Period) AS TimeMonth,
                       a.Freq,
                       a.NrgBal,
                       a.Siec,
                       a.Unit,
                       a.Geo,
                       l1.LabelEn AS TimeFrequency,
                       l2.LabelEn AS EnergyBalance,
                       l3.LabelEn AS SiecLabel,
                       l4.LabelEn AS UnitOfMeasure,
                       l5.LabelEn AS GeopiliticalEntity,
                       CAST(a.ObsValue AS FLOAT) AS Value,
                       a.ObsFlag,
                       a.ConfStatus,
                       a.IsDeleted,
                       a.ModifiedAtUtc
                    FROM #b AS b
                        JOIN Eurostat.arm.nrg_cb_gasm AS a
                            ON  a.Freq = b.K1
                            AND a.NrgBal = b.K2
                            AND a.Siec = b.K3
                            AND a.Unit = b.K4
                            AND a.Geo = b.K5
                            AND a.Period = b.Period
                        LEFT JOIN Eurostat.arm.DimensionCode AS l1
                            ON  l1.DatasetCode = 'nrg_cb_gasm'
                            AND l1.DimensionId = 'freq'
                            AND l1.Code = a.Freq
                        LEFT JOIN Eurostat.arm.DimensionCode AS l2
                            ON  l2.DatasetCode = 'nrg_cb_gasm'
                            AND l2.DimensionId = 'nrg_bal'
                            AND l2.Code = a.NrgBal
                        LEFT JOIN Eurostat.arm.DimensionCode AS l3
                            ON  l3.DatasetCode = 'nrg_cb_gasm'
                            AND l3.DimensionId = 'siec'
                            AND l3.Code = a.Siec
                        LEFT JOIN Eurostat.arm.DimensionCode AS l4
                            ON  l4.DatasetCode = 'nrg_cb_gasm'
                            AND l4.DimensionId = 'unit'
                            AND l4.Code = a.Unit
                        LEFT JOIN Eurostat.arm.DimensionCode AS l5
                            ON  l5.DatasetCode = 'nrg_cb_gasm'
                            AND l5.DimensionId = 'geo'
                            AND l5.Code = a.Geo
            )
            MERGE INTO ESTAT.nrg_cb_gasm AS dst
            USING src
                ON  dst.TimeYear = src.TimeYear
                AND dst.TimeMonth = src.TimeMonth
                AND dst.FreqCode = src.Freq
                AND dst.NrgBalCode = src.NrgBal
                AND dst.SiecCode = src.Siec
                AND dst.UnitCode = src.Unit
                AND dst.GeoCode = src.Geo
            WHEN MATCHED AND src.IsDeleted = 1 THEN
                DELETE
            WHEN MATCHED AND src.IsDeleted = 0
                         AND (dst.dlp_last_update IS NULL OR dst.dlp_last_update < src.ModifiedAtUtc) THEN
                UPDATE SET
                    dst.RecordDate = @now,
                    dst.API_Log_Id = NULL,
                    dst.TimeFrequency = src.TimeFrequency,
                    dst.EnergyBalance = src.EnergyBalance,
                    dst.SIEC = src.SiecLabel,
                    dst.UnitOfMeasure = src.UnitOfMeasure,
                    dst.GeopiliticalEntity = src.GeopiliticalEntity,
                    dst.Value = src.Value,
                    dst.ObsFlag = src.ObsFlag,
                    dst.ConfStatus = src.ConfStatus,
                    dst.dlp_last_update = src.ModifiedAtUtc,
                    dst.update_timestamp = @now,
                    dst.IsDLP = 1
            WHEN NOT MATCHED BY TARGET AND src.IsDeleted = 0 THEN
                INSERT (RecordDate, API_Log_Id, TimeFrequency, EnergyBalance, SIEC, UnitOfMeasure, GeopiliticalEntity, TimeYear, TimeMonth, Value,
                        FreqCode, NrgBalCode, SiecCode, UnitCode, GeoCode, ObsFlag, ConfStatus, dlp_last_update, update_timestamp, IsDLP)
                VALUES (@now, NULL, src.TimeFrequency, src.EnergyBalance, src.SiecLabel, src.UnitOfMeasure, src.GeopiliticalEntity, src.TimeYear, src.TimeMonth, src.Value,
                        src.Freq, src.NrgBal, src.Siec, src.Unit, src.Geo, src.ObsFlag, src.ConfStatus, src.ModifiedAtUtc, @now, 1)
            OUTPUT $action INTO @MergeResults (Action);

            EXEC conduit.usp_Log_Loader_Results @LoaderName, @TableName, @MergeResults;

            COMMIT TRANSACTION;

            SELECT TOP (1) @cM = b.ModifiedAtUtc,
                           @c1 = b.K1,
                           @c2 = b.K2,
                           @c3 = b.K3,
                           @c4 = b.K4,
                           @c5 = b.K5,
                           @cP = b.Period
                FROM #b AS b
                ORDER BY b.ModifiedAtUtc DESC, b.K1 DESC, b.K2 DESC, b.K3 DESC, b.K4 DESC, b.K5 DESC, b.Period DESC;

            SET @Batches += 1;

            IF (@n < @BatchRows)
                BEGIN
                    SET @PartDone = 1;
                END
        END

    IF (@PartDone = 0)
        BEGIN
            SET @Pending = 1;
        END

    -- =================================================================================
    -- Part 3: nrg_cb_pem (keys freq, siec, unit, geo)
    -- =================================================================================
    SET @TableName = 'ESTAT.nrg_cb_pem';
    SET @lo = NULL;
    SET @upTo = NULL;

    SELECT @lo = DATEADD(MINUTE, -@LookbackMinutes, MAX(m.dlp_last_update))
        FROM ESTAT.nrg_cb_pem AS m;

    IF (@lo IS NULL)
        BEGIN
            SET @lo = '1900-01-01';
        END

    SELECT @upTo = MAX(a.ModifiedAtUtc)
        FROM Eurostat.arm.nrg_cb_pem AS a;

    SET @cM = @lo;
    SET @c1 = '';
    SET @c2 = '';
    SET @c3 = '';
    SET @c4 = '';
    SET @c5 = '';
    SET @cP = '0001-01-01';
    SET @PartDone = CASE WHEN @upTo IS NULL THEN 1 ELSE 0 END;

    WHILE (@PartDone = 0 AND DATEDIFF(SECOND, @started, SYSUTCDATETIME()) < @MaxSeconds)
        BEGIN
            TRUNCATE TABLE #b;

            INSERT INTO #b (ModifiedAtUtc, K1, K2, K3, K4, K5, Period)
                SELECT TOP (@BatchRows) a.ModifiedAtUtc, a.Freq, a.Siec, a.Unit, a.Geo, '', a.Period
                    FROM Eurostat.arm.nrg_cb_pem AS a
                        -- P6c: Mako's twin of this arm row, if any: one seek on its merge key.
                        OUTER APPLY (
                            SELECT TOP (1) CAST(1 AS BIT) AS Found,
                                   m.dlp_last_update AS Stamp
                                FROM ESTAT.nrg_cb_pem AS m WITH (FORCESEEK (UX_nrg_cb_pem_NaturalKey (TimeYear, TimeMonth, FreqCode, SiecCode, UnitCode, GeoCode)))
                                WHERE m.TimeYear = YEAR(a.Period)
                                  AND m.TimeMonth = MONTH(a.Period)
                                  AND m.FreqCode = a.Freq
                                  AND m.SiecCode = a.Siec
                                  AND m.UnitCode = a.Unit
                                  AND m.GeoCode = a.Geo
                        ) AS tw
                    WHERE a.ModifiedAtUtc >= @cM
                      AND a.ModifiedAtUtc <= @upTo
                      AND (   a.ModifiedAtUtc > @cM
                           OR a.Freq > @c1
                           OR (a.Freq = @c1 AND a.Siec > @c2)
                           OR (a.Freq = @c1 AND a.Siec = @c2 AND a.Unit > @c3)
                           OR (a.Freq = @c1 AND a.Siec = @c2 AND a.Unit = @c3 AND a.Geo > @c4)
                           OR (a.Freq = @c1 AND a.Siec = @c2 AND a.Unit = @c3 AND a.Geo = @c4 AND a.Period > @cP))
                      -- P6c: only rows the MERGE acts on (see the header): a live row Mako lacks or holds with
                      -- no or an older stamp, a tombstone whose row Mako still holds.
                      AND (   (a.IsDeleted = 0 AND (tw.Stamp IS NULL OR tw.Stamp < a.ModifiedAtUtc))
                           OR (a.IsDeleted = 1 AND tw.Found = 1))
                    ORDER BY a.ModifiedAtUtc, a.Freq, a.Siec, a.Unit, a.Geo, a.Period;

            SET @n = @@ROWCOUNT;

            IF (@n = 0)
                BEGIN
                    SET @PartDone = 1;
                    BREAK;
                END

            SET @Bad = NULL;

            SELECT TOP (1) @Bad = CONCAT(a.Freq, N'.', a.Siec, N'.', a.Unit, N'.', a.Geo, N' ', CONVERT(CHAR(7), a.Period, 23))
                FROM #b AS b
                    JOIN Eurostat.arm.nrg_cb_pem AS a
                        ON  a.Freq = b.K1
                        AND a.Siec = b.K2
                        AND a.Unit = b.K3
                        AND a.Geo = b.K4
                        AND a.Period = b.Period
                    LEFT JOIN Eurostat.arm.DimensionCode AS l1
                        ON  l1.DatasetCode = 'nrg_cb_pem'
                        AND l1.DimensionId = 'freq'
                        AND l1.Code = a.Freq
                    LEFT JOIN Eurostat.arm.DimensionCode AS l2
                        ON  l2.DatasetCode = 'nrg_cb_pem'
                        AND l2.DimensionId = 'siec'
                        AND l2.Code = a.Siec
                    LEFT JOIN Eurostat.arm.DimensionCode AS l3
                        ON  l3.DatasetCode = 'nrg_cb_pem'
                        AND l3.DimensionId = 'unit'
                        AND l3.Code = a.Unit
                    LEFT JOIN Eurostat.arm.DimensionCode AS l4
                        ON  l4.DatasetCode = 'nrg_cb_pem'
                        AND l4.DimensionId = 'geo'
                        AND l4.Code = a.Geo
                WHERE a.IsDeleted = 0
                  AND (l1.LabelEn IS NULL OR l2.LabelEn IS NULL OR l3.LabelEn IS NULL OR l4.LabelEn IS NULL);

            IF (@Bad IS NOT NULL)
                BEGIN
                    SET @Errors += CONCAT(N' ', @TableName, N': a live arm row has a code with no label (', @Bad, N'); the part stopped before that batch.');
                    BREAK;
                END

            DELETE FROM @MergeResults;
            SET @now = CURRENT_TIMESTAMP;

            BEGIN TRANSACTION;

            WITH src AS (
                SELECT YEAR(a.Period) AS TimeYear,
                       MONTH(a.Period) AS TimeMonth,
                       a.Freq,
                       a.Siec,
                       a.Unit,
                       a.Geo,
                       l1.LabelEn AS TimeFrequency,
                       l2.LabelEn AS SiecLabel,
                       l3.LabelEn AS UnitOfMeasure,
                       l4.LabelEn AS GeopiliticalEntity,
                       CAST(a.ObsValue AS FLOAT) AS Value,
                       a.ObsFlag,
                       a.ConfStatus,
                       a.IsDeleted,
                       a.ModifiedAtUtc
                    FROM #b AS b
                        JOIN Eurostat.arm.nrg_cb_pem AS a
                            ON  a.Freq = b.K1
                            AND a.Siec = b.K2
                            AND a.Unit = b.K3
                            AND a.Geo = b.K4
                            AND a.Period = b.Period
                        LEFT JOIN Eurostat.arm.DimensionCode AS l1
                            ON  l1.DatasetCode = 'nrg_cb_pem'
                            AND l1.DimensionId = 'freq'
                            AND l1.Code = a.Freq
                        LEFT JOIN Eurostat.arm.DimensionCode AS l2
                            ON  l2.DatasetCode = 'nrg_cb_pem'
                            AND l2.DimensionId = 'siec'
                            AND l2.Code = a.Siec
                        LEFT JOIN Eurostat.arm.DimensionCode AS l3
                            ON  l3.DatasetCode = 'nrg_cb_pem'
                            AND l3.DimensionId = 'unit'
                            AND l3.Code = a.Unit
                        LEFT JOIN Eurostat.arm.DimensionCode AS l4
                            ON  l4.DatasetCode = 'nrg_cb_pem'
                            AND l4.DimensionId = 'geo'
                            AND l4.Code = a.Geo
            )
            MERGE INTO ESTAT.nrg_cb_pem AS dst
            USING src
                ON  dst.TimeYear = src.TimeYear
                AND dst.TimeMonth = src.TimeMonth
                AND dst.FreqCode = src.Freq
                AND dst.SiecCode = src.Siec
                AND dst.UnitCode = src.Unit
                AND dst.GeoCode = src.Geo
            WHEN MATCHED AND src.IsDeleted = 1 THEN
                DELETE
            WHEN MATCHED AND src.IsDeleted = 0
                         AND (dst.dlp_last_update IS NULL OR dst.dlp_last_update < src.ModifiedAtUtc) THEN
                UPDATE SET
                    dst.RecordDate = @now,
                    dst.API_Log_Id = NULL,
                    dst.TimeFrequency = src.TimeFrequency,
                    dst.SIEC = src.SiecLabel,
                    dst.UnitOfMeasure = src.UnitOfMeasure,
                    dst.GeopiliticalEntity = src.GeopiliticalEntity,
                    dst.Value = src.Value,
                    dst.ObsFlag = src.ObsFlag,
                    dst.ConfStatus = src.ConfStatus,
                    dst.dlp_last_update = src.ModifiedAtUtc,
                    dst.update_timestamp = @now,
                    dst.IsDLP = 1
            WHEN NOT MATCHED BY TARGET AND src.IsDeleted = 0 THEN
                INSERT (RecordDate, API_Log_Id, TimeFrequency, SIEC, UnitOfMeasure, GeopiliticalEntity, TimeYear, TimeMonth, Value,
                        FreqCode, SiecCode, UnitCode, GeoCode, ObsFlag, ConfStatus, dlp_last_update, update_timestamp, IsDLP)
                VALUES (@now, NULL, src.TimeFrequency, src.SiecLabel, src.UnitOfMeasure, src.GeopiliticalEntity, src.TimeYear, src.TimeMonth, src.Value,
                        src.Freq, src.Siec, src.Unit, src.Geo, src.ObsFlag, src.ConfStatus, src.ModifiedAtUtc, @now, 1)
            OUTPUT $action INTO @MergeResults (Action);

            EXEC conduit.usp_Log_Loader_Results @LoaderName, @TableName, @MergeResults;

            COMMIT TRANSACTION;

            SELECT TOP (1) @cM = b.ModifiedAtUtc,
                           @c1 = b.K1,
                           @c2 = b.K2,
                           @c3 = b.K3,
                           @c4 = b.K4,
                           @c5 = b.K5,
                           @cP = b.Period
                FROM #b AS b
                ORDER BY b.ModifiedAtUtc DESC, b.K1 DESC, b.K2 DESC, b.K3 DESC, b.K4 DESC, b.K5 DESC, b.Period DESC;

            SET @Batches += 1;

            IF (@n < @BatchRows)
                BEGIN
                    SET @PartDone = 1;
                END
        END

    IF (@PartDone = 0)
        BEGIN
            SET @Pending = 1;
        END

    -- =================================================================================
    -- Part 4: nrg_ti_gasm (keys freq, siec, partner, unit, geo)
    -- =================================================================================
    SET @TableName = 'ESTAT.nrg_ti_gasm';
    SET @lo = NULL;
    SET @upTo = NULL;

    SELECT @lo = DATEADD(MINUTE, -@LookbackMinutes, MAX(m.dlp_last_update))
        FROM ESTAT.nrg_ti_gasm AS m;

    IF (@lo IS NULL)
        BEGIN
            SET @lo = '1900-01-01';
        END

    SELECT @upTo = MAX(a.ModifiedAtUtc)
        FROM Eurostat.arm.nrg_ti_gasm AS a;

    SET @cM = @lo;
    SET @c1 = '';
    SET @c2 = '';
    SET @c3 = '';
    SET @c4 = '';
    SET @c5 = '';
    SET @cP = '0001-01-01';
    SET @PartDone = CASE WHEN @upTo IS NULL THEN 1 ELSE 0 END;

    WHILE (@PartDone = 0 AND DATEDIFF(SECOND, @started, SYSUTCDATETIME()) < @MaxSeconds)
        BEGIN
            TRUNCATE TABLE #b;

            INSERT INTO #b (ModifiedAtUtc, K1, K2, K3, K4, K5, Period)
                SELECT TOP (@BatchRows) a.ModifiedAtUtc, a.Freq, a.Siec, a.Partner, a.Unit, a.Geo, a.Period
                    FROM Eurostat.arm.nrg_ti_gasm AS a
                        -- P6c: Mako's twin of this arm row, if any: one seek on its merge key.
                        OUTER APPLY (
                            SELECT TOP (1) CAST(1 AS BIT) AS Found,
                                   m.dlp_last_update AS Stamp
                                FROM ESTAT.nrg_ti_gasm AS m WITH (FORCESEEK (UX_nrg_ti_gasm_NaturalKey (TimeYear, TimeMonth, FreqCode, SiecCode, PartnerCode, UnitCode, GeoCode)))
                                WHERE m.TimeYear = YEAR(a.Period)
                                  AND m.TimeMonth = MONTH(a.Period)
                                  AND m.FreqCode = a.Freq
                                  AND m.SiecCode = a.Siec
                                  AND m.PartnerCode = a.Partner
                                  AND m.UnitCode = a.Unit
                                  AND m.GeoCode = a.Geo
                        ) AS tw
                    WHERE a.ModifiedAtUtc >= @cM
                      AND a.ModifiedAtUtc <= @upTo
                      AND (   a.ModifiedAtUtc > @cM
                           OR a.Freq > @c1
                           OR (a.Freq = @c1 AND a.Siec > @c2)
                           OR (a.Freq = @c1 AND a.Siec = @c2 AND a.Partner > @c3)
                           OR (a.Freq = @c1 AND a.Siec = @c2 AND a.Partner = @c3 AND a.Unit > @c4)
                           OR (a.Freq = @c1 AND a.Siec = @c2 AND a.Partner = @c3 AND a.Unit = @c4 AND a.Geo > @c5)
                           OR (a.Freq = @c1 AND a.Siec = @c2 AND a.Partner = @c3 AND a.Unit = @c4 AND a.Geo = @c5 AND a.Period > @cP))
                      -- P6c: only rows the MERGE acts on (see the header): a live row Mako lacks or holds with
                      -- no or an older stamp, a tombstone whose row Mako still holds.
                      AND (   (a.IsDeleted = 0 AND (tw.Stamp IS NULL OR tw.Stamp < a.ModifiedAtUtc))
                           OR (a.IsDeleted = 1 AND tw.Found = 1))
                    ORDER BY a.ModifiedAtUtc, a.Freq, a.Siec, a.Partner, a.Unit, a.Geo, a.Period;

            SET @n = @@ROWCOUNT;

            IF (@n = 0)
                BEGIN
                    SET @PartDone = 1;
                    BREAK;
                END

            SET @Bad = NULL;

            SELECT TOP (1) @Bad = CONCAT(a.Freq, N'.', a.Siec, N'.', a.Partner, N'.', a.Unit, N'.', a.Geo, N' ', CONVERT(CHAR(7), a.Period, 23))
                FROM #b AS b
                    JOIN Eurostat.arm.nrg_ti_gasm AS a
                        ON  a.Freq = b.K1
                        AND a.Siec = b.K2
                        AND a.Partner = b.K3
                        AND a.Unit = b.K4
                        AND a.Geo = b.K5
                        AND a.Period = b.Period
                    LEFT JOIN Eurostat.arm.DimensionCode AS l1
                        ON  l1.DatasetCode = 'nrg_ti_gasm'
                        AND l1.DimensionId = 'freq'
                        AND l1.Code = a.Freq
                    LEFT JOIN Eurostat.arm.DimensionCode AS l2
                        ON  l2.DatasetCode = 'nrg_ti_gasm'
                        AND l2.DimensionId = 'siec'
                        AND l2.Code = a.Siec
                    LEFT JOIN Eurostat.arm.DimensionCode AS l3
                        ON  l3.DatasetCode = 'nrg_ti_gasm'
                        AND l3.DimensionId = 'partner'
                        AND l3.Code = a.Partner
                    LEFT JOIN Eurostat.arm.DimensionCode AS l4
                        ON  l4.DatasetCode = 'nrg_ti_gasm'
                        AND l4.DimensionId = 'unit'
                        AND l4.Code = a.Unit
                    LEFT JOIN Eurostat.arm.DimensionCode AS l5
                        ON  l5.DatasetCode = 'nrg_ti_gasm'
                        AND l5.DimensionId = 'geo'
                        AND l5.Code = a.Geo
                WHERE a.IsDeleted = 0
                  AND (l1.LabelEn IS NULL OR l2.LabelEn IS NULL OR l3.LabelEn IS NULL OR l4.LabelEn IS NULL OR l5.LabelEn IS NULL);

            IF (@Bad IS NOT NULL)
                BEGIN
                    SET @Errors += CONCAT(N' ', @TableName, N': a live arm row has a code with no label (', @Bad, N'); the part stopped before that batch.');
                    BREAK;
                END

            DELETE FROM @MergeResults;
            SET @now = CURRENT_TIMESTAMP;

            BEGIN TRANSACTION;

            WITH src AS (
                SELECT YEAR(a.Period) AS TimeYear,
                       MONTH(a.Period) AS TimeMonth,
                       a.Freq,
                       a.Siec,
                       a.Partner,
                       a.Unit,
                       a.Geo,
                       l1.LabelEn AS TimeFrequency,
                       l2.LabelEn AS SiecLabel,
                       l3.LabelEn AS PartnerLabel,
                       l4.LabelEn AS UnitOfMeasure,
                       l5.LabelEn AS GeopiliticalEntity,
                       CAST(a.ObsValue AS FLOAT) AS Value,
                       a.ObsFlag,
                       a.ConfStatus,
                       a.IsDeleted,
                       a.ModifiedAtUtc
                    FROM #b AS b
                        JOIN Eurostat.arm.nrg_ti_gasm AS a
                            ON  a.Freq = b.K1
                            AND a.Siec = b.K2
                            AND a.Partner = b.K3
                            AND a.Unit = b.K4
                            AND a.Geo = b.K5
                            AND a.Period = b.Period
                        LEFT JOIN Eurostat.arm.DimensionCode AS l1
                            ON  l1.DatasetCode = 'nrg_ti_gasm'
                            AND l1.DimensionId = 'freq'
                            AND l1.Code = a.Freq
                        LEFT JOIN Eurostat.arm.DimensionCode AS l2
                            ON  l2.DatasetCode = 'nrg_ti_gasm'
                            AND l2.DimensionId = 'siec'
                            AND l2.Code = a.Siec
                        LEFT JOIN Eurostat.arm.DimensionCode AS l3
                            ON  l3.DatasetCode = 'nrg_ti_gasm'
                            AND l3.DimensionId = 'partner'
                            AND l3.Code = a.Partner
                        LEFT JOIN Eurostat.arm.DimensionCode AS l4
                            ON  l4.DatasetCode = 'nrg_ti_gasm'
                            AND l4.DimensionId = 'unit'
                            AND l4.Code = a.Unit
                        LEFT JOIN Eurostat.arm.DimensionCode AS l5
                            ON  l5.DatasetCode = 'nrg_ti_gasm'
                            AND l5.DimensionId = 'geo'
                            AND l5.Code = a.Geo
            )
            MERGE INTO ESTAT.nrg_ti_gasm AS dst
            USING src
                ON  dst.TimeYear = src.TimeYear
                AND dst.TimeMonth = src.TimeMonth
                AND dst.FreqCode = src.Freq
                AND dst.SiecCode = src.Siec
                AND dst.PartnerCode = src.Partner
                AND dst.UnitCode = src.Unit
                AND dst.GeoCode = src.Geo
            WHEN MATCHED AND src.IsDeleted = 1 THEN
                DELETE
            WHEN MATCHED AND src.IsDeleted = 0
                         AND (dst.dlp_last_update IS NULL OR dst.dlp_last_update < src.ModifiedAtUtc) THEN
                UPDATE SET
                    dst.RecordDate = @now,
                    dst.API_Log_Id = NULL,
                    dst.TimeFrequency = src.TimeFrequency,
                    dst.SIEC = src.SiecLabel,
                    dst.Partner = src.PartnerLabel,
                    dst.UnitOfMeasure = src.UnitOfMeasure,
                    dst.GeopiliticalEntity = src.GeopiliticalEntity,
                    dst.Value = src.Value,
                    dst.ObsFlag = src.ObsFlag,
                    dst.ConfStatus = src.ConfStatus,
                    dst.dlp_last_update = src.ModifiedAtUtc,
                    dst.update_timestamp = @now,
                    dst.IsDLP = 1
            WHEN NOT MATCHED BY TARGET AND src.IsDeleted = 0 THEN
                INSERT (RecordDate, API_Log_Id, TimeFrequency, SIEC, Partner, UnitOfMeasure, GeopiliticalEntity, TimeYear, TimeMonth, Value,
                        FreqCode, SiecCode, PartnerCode, UnitCode, GeoCode, ObsFlag, ConfStatus, dlp_last_update, update_timestamp, IsDLP)
                VALUES (@now, NULL, src.TimeFrequency, src.SiecLabel, src.PartnerLabel, src.UnitOfMeasure, src.GeopiliticalEntity, src.TimeYear, src.TimeMonth, src.Value,
                        src.Freq, src.Siec, src.Partner, src.Unit, src.Geo, src.ObsFlag, src.ConfStatus, src.ModifiedAtUtc, @now, 1)
            OUTPUT $action INTO @MergeResults (Action);

            EXEC conduit.usp_Log_Loader_Results @LoaderName, @TableName, @MergeResults;

            COMMIT TRANSACTION;

            SELECT TOP (1) @cM = b.ModifiedAtUtc,
                           @c1 = b.K1,
                           @c2 = b.K2,
                           @c3 = b.K3,
                           @c4 = b.K4,
                           @c5 = b.K5,
                           @cP = b.Period
                FROM #b AS b
                ORDER BY b.ModifiedAtUtc DESC, b.K1 DESC, b.K2 DESC, b.K3 DESC, b.K4 DESC, b.K5 DESC, b.Period DESC;

            SET @Batches += 1;

            SET @Msg = CONCAT(N'DLP.merge_eurostat: nrg_ti_gasm merged through ', CONVERT(CHAR(23), @cM, 121), N' UTC (batch ', @Batches, N').');
            RAISERROR(N'%s', 0, 1, @Msg) WITH NOWAIT;

            IF (@n < @BatchRows)
                BEGIN
                    SET @PartDone = 1;
                END
        END

    IF (@PartDone = 0)
        BEGIN
            SET @Pending = 1;
        END

    -- =================================================================================
    -- Part 5: nrg_te_gasm (keys freq, siec, partner, unit, geo)
    -- =================================================================================
    SET @TableName = 'ESTAT.nrg_te_gasm';
    SET @lo = NULL;
    SET @upTo = NULL;

    SELECT @lo = DATEADD(MINUTE, -@LookbackMinutes, MAX(m.dlp_last_update))
        FROM ESTAT.nrg_te_gasm AS m;

    IF (@lo IS NULL)
        BEGIN
            SET @lo = '1900-01-01';
        END

    SELECT @upTo = MAX(a.ModifiedAtUtc)
        FROM Eurostat.arm.nrg_te_gasm AS a;

    SET @cM = @lo;
    SET @c1 = '';
    SET @c2 = '';
    SET @c3 = '';
    SET @c4 = '';
    SET @c5 = '';
    SET @cP = '0001-01-01';
    SET @PartDone = CASE WHEN @upTo IS NULL THEN 1 ELSE 0 END;

    WHILE (@PartDone = 0 AND DATEDIFF(SECOND, @started, SYSUTCDATETIME()) < @MaxSeconds)
        BEGIN
            TRUNCATE TABLE #b;

            INSERT INTO #b (ModifiedAtUtc, K1, K2, K3, K4, K5, Period)
                SELECT TOP (@BatchRows) a.ModifiedAtUtc, a.Freq, a.Siec, a.Partner, a.Unit, a.Geo, a.Period
                    FROM Eurostat.arm.nrg_te_gasm AS a
                        -- P6c: Mako's twin of this arm row, if any: one seek on its merge key.
                        OUTER APPLY (
                            SELECT TOP (1) CAST(1 AS BIT) AS Found,
                                   m.dlp_last_update AS Stamp
                                FROM ESTAT.nrg_te_gasm AS m WITH (FORCESEEK (UX_nrg_te_gasm_NaturalKey (TimeYear, TimeMonth, FreqCode, SiecCode, PartnerCode, UnitCode, GeoCode)))
                                WHERE m.TimeYear = YEAR(a.Period)
                                  AND m.TimeMonth = MONTH(a.Period)
                                  AND m.FreqCode = a.Freq
                                  AND m.SiecCode = a.Siec
                                  AND m.PartnerCode = a.Partner
                                  AND m.UnitCode = a.Unit
                                  AND m.GeoCode = a.Geo
                        ) AS tw
                    WHERE a.ModifiedAtUtc >= @cM
                      AND a.ModifiedAtUtc <= @upTo
                      AND (   a.ModifiedAtUtc > @cM
                           OR a.Freq > @c1
                           OR (a.Freq = @c1 AND a.Siec > @c2)
                           OR (a.Freq = @c1 AND a.Siec = @c2 AND a.Partner > @c3)
                           OR (a.Freq = @c1 AND a.Siec = @c2 AND a.Partner = @c3 AND a.Unit > @c4)
                           OR (a.Freq = @c1 AND a.Siec = @c2 AND a.Partner = @c3 AND a.Unit = @c4 AND a.Geo > @c5)
                           OR (a.Freq = @c1 AND a.Siec = @c2 AND a.Partner = @c3 AND a.Unit = @c4 AND a.Geo = @c5 AND a.Period > @cP))
                      -- P6c: only rows the MERGE acts on (see the header): a live row Mako lacks or holds with
                      -- no or an older stamp, a tombstone whose row Mako still holds.
                      AND (   (a.IsDeleted = 0 AND (tw.Stamp IS NULL OR tw.Stamp < a.ModifiedAtUtc))
                           OR (a.IsDeleted = 1 AND tw.Found = 1))
                    ORDER BY a.ModifiedAtUtc, a.Freq, a.Siec, a.Partner, a.Unit, a.Geo, a.Period;

            SET @n = @@ROWCOUNT;

            IF (@n = 0)
                BEGIN
                    SET @PartDone = 1;
                    BREAK;
                END

            SET @Bad = NULL;

            SELECT TOP (1) @Bad = CONCAT(a.Freq, N'.', a.Siec, N'.', a.Partner, N'.', a.Unit, N'.', a.Geo, N' ', CONVERT(CHAR(7), a.Period, 23))
                FROM #b AS b
                    JOIN Eurostat.arm.nrg_te_gasm AS a
                        ON  a.Freq = b.K1
                        AND a.Siec = b.K2
                        AND a.Partner = b.K3
                        AND a.Unit = b.K4
                        AND a.Geo = b.K5
                        AND a.Period = b.Period
                    LEFT JOIN Eurostat.arm.DimensionCode AS l1
                        ON  l1.DatasetCode = 'nrg_te_gasm'
                        AND l1.DimensionId = 'freq'
                        AND l1.Code = a.Freq
                    LEFT JOIN Eurostat.arm.DimensionCode AS l2
                        ON  l2.DatasetCode = 'nrg_te_gasm'
                        AND l2.DimensionId = 'siec'
                        AND l2.Code = a.Siec
                    LEFT JOIN Eurostat.arm.DimensionCode AS l3
                        ON  l3.DatasetCode = 'nrg_te_gasm'
                        AND l3.DimensionId = 'partner'
                        AND l3.Code = a.Partner
                    LEFT JOIN Eurostat.arm.DimensionCode AS l4
                        ON  l4.DatasetCode = 'nrg_te_gasm'
                        AND l4.DimensionId = 'unit'
                        AND l4.Code = a.Unit
                    LEFT JOIN Eurostat.arm.DimensionCode AS l5
                        ON  l5.DatasetCode = 'nrg_te_gasm'
                        AND l5.DimensionId = 'geo'
                        AND l5.Code = a.Geo
                WHERE a.IsDeleted = 0
                  AND (l1.LabelEn IS NULL OR l2.LabelEn IS NULL OR l3.LabelEn IS NULL OR l4.LabelEn IS NULL OR l5.LabelEn IS NULL);

            IF (@Bad IS NOT NULL)
                BEGIN
                    SET @Errors += CONCAT(N' ', @TableName, N': a live arm row has a code with no label (', @Bad, N'); the part stopped before that batch.');
                    BREAK;
                END

            DELETE FROM @MergeResults;
            SET @now = CURRENT_TIMESTAMP;

            BEGIN TRANSACTION;

            WITH src AS (
                SELECT YEAR(a.Period) AS TimeYear,
                       MONTH(a.Period) AS TimeMonth,
                       a.Freq,
                       a.Siec,
                       a.Partner,
                       a.Unit,
                       a.Geo,
                       l1.LabelEn AS TimeFrequency,
                       l2.LabelEn AS SiecLabel,
                       l3.LabelEn AS PartnerLabel,
                       l4.LabelEn AS UnitOfMeasure,
                       l5.LabelEn AS GeopiliticalEntity,
                       CAST(a.ObsValue AS FLOAT) AS Value,
                       a.ObsFlag,
                       a.ConfStatus,
                       a.IsDeleted,
                       a.ModifiedAtUtc
                    FROM #b AS b
                        JOIN Eurostat.arm.nrg_te_gasm AS a
                            ON  a.Freq = b.K1
                            AND a.Siec = b.K2
                            AND a.Partner = b.K3
                            AND a.Unit = b.K4
                            AND a.Geo = b.K5
                            AND a.Period = b.Period
                        LEFT JOIN Eurostat.arm.DimensionCode AS l1
                            ON  l1.DatasetCode = 'nrg_te_gasm'
                            AND l1.DimensionId = 'freq'
                            AND l1.Code = a.Freq
                        LEFT JOIN Eurostat.arm.DimensionCode AS l2
                            ON  l2.DatasetCode = 'nrg_te_gasm'
                            AND l2.DimensionId = 'siec'
                            AND l2.Code = a.Siec
                        LEFT JOIN Eurostat.arm.DimensionCode AS l3
                            ON  l3.DatasetCode = 'nrg_te_gasm'
                            AND l3.DimensionId = 'partner'
                            AND l3.Code = a.Partner
                        LEFT JOIN Eurostat.arm.DimensionCode AS l4
                            ON  l4.DatasetCode = 'nrg_te_gasm'
                            AND l4.DimensionId = 'unit'
                            AND l4.Code = a.Unit
                        LEFT JOIN Eurostat.arm.DimensionCode AS l5
                            ON  l5.DatasetCode = 'nrg_te_gasm'
                            AND l5.DimensionId = 'geo'
                            AND l5.Code = a.Geo
            )
            MERGE INTO ESTAT.nrg_te_gasm AS dst
            USING src
                ON  dst.TimeYear = src.TimeYear
                AND dst.TimeMonth = src.TimeMonth
                AND dst.FreqCode = src.Freq
                AND dst.SiecCode = src.Siec
                AND dst.PartnerCode = src.Partner
                AND dst.UnitCode = src.Unit
                AND dst.GeoCode = src.Geo
            WHEN MATCHED AND src.IsDeleted = 1 THEN
                DELETE
            WHEN MATCHED AND src.IsDeleted = 0
                         AND (dst.dlp_last_update IS NULL OR dst.dlp_last_update < src.ModifiedAtUtc) THEN
                UPDATE SET
                    dst.RecordDate = @now,
                    dst.API_Log_Id = NULL,
                    dst.TimeFrequency = src.TimeFrequency,
                    dst.SIEC = src.SiecLabel,
                    dst.Partner = src.PartnerLabel,
                    dst.UnitOfMeasure = src.UnitOfMeasure,
                    dst.GeopiliticalEntity = src.GeopiliticalEntity,
                    dst.Value = src.Value,
                    dst.ObsFlag = src.ObsFlag,
                    dst.ConfStatus = src.ConfStatus,
                    dst.dlp_last_update = src.ModifiedAtUtc,
                    dst.update_timestamp = @now,
                    dst.IsDLP = 1
            WHEN NOT MATCHED BY TARGET AND src.IsDeleted = 0 THEN
                INSERT (RecordDate, API_Log_Id, TimeFrequency, SIEC, Partner, UnitOfMeasure, GeopiliticalEntity, TimeYear, TimeMonth, Value,
                        FreqCode, SiecCode, PartnerCode, UnitCode, GeoCode, ObsFlag, ConfStatus, dlp_last_update, update_timestamp, IsDLP)
                VALUES (@now, NULL, src.TimeFrequency, src.SiecLabel, src.PartnerLabel, src.UnitOfMeasure, src.GeopiliticalEntity, src.TimeYear, src.TimeMonth, src.Value,
                        src.Freq, src.Siec, src.Partner, src.Unit, src.Geo, src.ObsFlag, src.ConfStatus, src.ModifiedAtUtc, @now, 1)
            OUTPUT $action INTO @MergeResults (Action);

            EXEC conduit.usp_Log_Loader_Results @LoaderName, @TableName, @MergeResults;

            COMMIT TRANSACTION;

            SELECT TOP (1) @cM = b.ModifiedAtUtc,
                           @c1 = b.K1,
                           @c2 = b.K2,
                           @c3 = b.K3,
                           @c4 = b.K4,
                           @c5 = b.K5,
                           @cP = b.Period
                FROM #b AS b
                ORDER BY b.ModifiedAtUtc DESC, b.K1 DESC, b.K2 DESC, b.K3 DESC, b.K4 DESC, b.K5 DESC, b.Period DESC;

            SET @Batches += 1;

            SET @Msg = CONCAT(N'DLP.merge_eurostat: nrg_te_gasm merged through ', CONVERT(CHAR(23), @cM, 121), N' UTC (batch ', @Batches, N').');
            RAISERROR(N'%s', 0, 1, @Msg) WITH NOWAIT;

            IF (@n < @BatchRows)
                BEGIN
                    SET @PartDone = 1;
                END
        END

    IF (@PartDone = 0)
        BEGIN
            SET @Pending = 1;
        END

    EXEC sp_releaseapplock @Resource = N'DLP.merge_eurostat', @LockOwner = 'Session';

    IF (@Pending = 0)
        BEGIN
            SET @CaughtUp = 1;
            PRINT CONCAT('DLP.merge_eurostat: caught up (', @Batches, ' batch(es)).');
        END
    ELSE
        BEGIN
            SET @CaughtUp = 0;
            PRINT CONCAT('DLP.merge_eurostat: NOT caught up - stopped after ', @Batches, ' batch(es) (the ', @MaxSeconds,
                         ' s budget ran out, or a part stopped). The next run resumes from the watermark.');
        END

    IF (@Errors <> N'')
        BEGIN
            SET @Msg = CONCAT(N'DLP.merge_eurostat:', @Errors);
            THROW 51695, @Msg, 1;
        END

    END TRY
    BEGIN CATCH
        -- Roll back first (with XACT_ABORT ON the transaction is doomed), release the lock,
        -- then re-raise to the caller: the chain logs it as this step's failure.
        IF (XACT_STATE() <> 0)
            BEGIN
                ROLLBACK TRANSACTION;
            END

        IF (APPLOCK_MODE('public', N'DLP.merge_eurostat', 'Session') <> 'NoLock')
            BEGIN
                EXEC sp_releaseapplock @Resource = N'DLP.merge_eurostat', @LockOwner = 'Session';
            END;

        THROW;
    END CATCH
END;
GO

SET NOEXEC OFF;
GO
