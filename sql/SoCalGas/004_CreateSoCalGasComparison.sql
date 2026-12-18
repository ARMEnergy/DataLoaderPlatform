USE [SoCalGas];
GO

-- =====================================================================================
-- SoCalGas 004 - arm.usp_CompareArmToMako (design P9, §8.5, §10 steps 5 and 9)
--
-- WHERE IT RUNS    ARMH-OPSDB01 / database SoCalGas. The proc READS Mako; it never writes it.
--                  Every Mako reference is dynamic SQL, so the proc compiles whatever Mako's
--                  shape: before SH1 it parses ReportDate/ReportHour from vendor.API_Info_Log
--                  as the legacy views do; after SH1 it reads the new columns (falling back to
--                  the log for a legacy row SH2 has not reached yet).
-- WHAT IT CHANGES  CREATE OR ALTER of arm.usp_CompareArmToMako. Nothing else.
-- ORDER (§10)      Step 2, after 003. Daily in the shadow (gates G1-G4), and after the switch
--                  (step 9). Dropped later with the legacy objects (step 12).
-- RE-RUNNABLE      Yes. REVERT: DROP PROCEDURE arm.usp_CompareArmToMako.
--
-- R4: the arm side is the three arm.vw_Mako_* views of 003 - exactly what the merge writes.
--   DailyOpsLatest      arm.vw_Mako_DailyOpsLatest   vs Mako source 1, key (page, group,
--                       category, operation, CategoryDate). Only pages arm holds are compared.
--   DailyOpsVersions    arm.vw_Mako_DailyOpsVersions vs Mako source 4: DLP vintages by
--                       (page, VintageAt, key); legacy vintages through gate G1.
--   MaintenanceVintage  arm.vw_Mako_MaintenanceVintage vs Mako source 5: DLP vintages by
--                       (report day, key); legacy vintages through gate G4.
-- Values compare as FLOAT with a relative tolerance of 1e-6 (legacy values went through
-- single precision: integers above 2^24 are multiples of 8, §9.5).
--
-- Output: (TablePair, Issue, KeyValues, ColumnName, ArmValue, MakoValue, DayBlock), the shape of
-- arm.usp_CompareArmToDbo plus DayBlock = the class:
--   SUMMARY          per pair: window, counts, uncapped issue counts
--   MISSING_IN_MAKO / MISSING_IN_ARM / VALUE_DIFF   key-level differences. VALUE_DIFF classes:
--                    DLP (a merge-written row differs: a defect), PRE_FINAL (source 1: the legacy
--                    vintage matched an earlier arm version, so it was not the final), UNMATCHED
--   GATE             one row per gate criterion; ColumnName = PASS / FAIL / INFO
--   VINTAGE_MISS     a legacy vintage that no arm version matches (G1, G3b), with its class:
--                    CAPTURE_MISS (fails the gate), FIRST_SHADOW_DAY (source 1, @ShadowFrom only),
--                    BEFORE_ARM (fetched before arm's first live poll, or its page has no arm
--                    version). A legacy hourly vintage whose Central label is not the page it holds
--                    (defect 3) is matched by its page and counted as CENTRAL_LABEL in the G1 INFO row.
-- Gates (§10 step 5):
--   G1  every legacy source-4 vintage fetched during the shadow equals, on all its cells, some
--       arm version of the same page (page = its Estimate column date). Zero CAPTURE_MISS.
--   G2  every page's latest arm version is stamped >= 20:00 PT on its own day (or later).
--   G3a source 1 key sets identical on the pages both hold (0 MISSING_IN_* on legacy pages).
--   G3b every legacy source-1 vintage equals some arm version of its page (not necessarily the
--       latest: no column is final at first read, §13a item 10); unmatched only on @ShadowFrom.
--   G4  each day's legacy maintenance vintage and the arm state at that day's first W read have
--       identical key sets; VALUE_DIFF only where Last Published moved after the legacy read
--       (class LP_MOVED; anything else is UNEXPLAINED).
--
-- Parameters
--   @Date / @DateTo  window on the page date / report day. @Date alone = one day. Both NULL =
--                    arm's own MIN..MAX (pages and report days).
--   @TablePair       DailyOpsLatest | DailyOpsVersions | MaintenanceVintage | NULL = all three.
--   @ShadowFrom      the first shadow day: legacy vintages fetched before arm's first live read,
--                    and source-1 vintages of that day, are classified, not failed.
-- =====================================================================================

CREATE OR ALTER PROCEDURE arm.usp_CompareArmToMako
    @Date            DATE    = NULL,
    @DateTo          DATE    = NULL,
    @TablePair       SYSNAME = NULL,
    @MaxRowsPerIssue INT     = 1000,
    @ShadowFrom      DATE    = NULL
AS
BEGIN
    SET NOCOUNT ON;

    DECLARE @sql        NVARCHAR(MAX),
            @HasNew     INT,
            @rd         NVARCHAR(1000),
            @rh         NVARCHAR(1000),
            @va         NVARCHAR(1000),
            @dlp        NVARCHAR(200),
            @lo         DATE,
            @hi         DATE,
            @FirstLive  DATETIMEOFFSET(0),
            @ShadowStart DATETIMEOFFSET(0),
            @Versions   BIGINT,
            @ArmRows    BIGINT,
            @MakoRows   BIGINT,
            @MissMako   BIGINT,
            @MissArm    BIGINT,
            @Diffs      BIGINT,
            @Fail       BIGINT,
            @Info       BIGINT;

    IF (@TablePair IS NOT NULL AND @TablePair NOT IN (N'DailyOpsLatest', N'DailyOpsVersions', N'MaintenanceVintage'))
        BEGIN
            THROW 51610, N'arm.usp_CompareArmToMako: @TablePair must be DailyOpsLatest, DailyOpsVersions, MaintenanceVintage or NULL.', 1;
        END

    IF (@Date IS NULL AND @DateTo IS NOT NULL)
        BEGIN
            THROW 51610, N'arm.usp_CompareArmToMako: @DateTo needs @Date.', 1;
        END

    IF (@MaxRowsPerIssue IS NULL OR @MaxRowsPerIssue < 1)
        BEGIN
            SET @MaxRowsPerIssue = 1000;
        END

    -- ---- window ----------------------------------------------------------------------------
    IF (@Date IS NOT NULL)
        BEGIN
            SET @lo = @Date;
            SET @hi = ISNULL(@DateTo, @Date);
        END
    ELSE
        BEGIN
            SELECT @lo = MIN(x.D),
                   @hi = MAX(x.D)
                FROM (
                    SELECT v.EstimateDate AS D
                        FROM arm.DailyOpsVersion AS v
                    UNION ALL
                    SELECT r.ReportDay
                        FROM arm.LedgerRead AS r
                ) AS x;
        END

    SELECT @FirstLive = MIN(v.FirstSeenAt)
        FROM arm.DailyOpsVersion AS v
        WHERE v.FirstSeenBy = 'L';

    -- A legacy vintage fetched before arm's first live poll (or before @ShadowFrom) cannot be
    -- matched by construction: it is classified BEFORE_ARM, never a capture miss.
    IF (@ShadowFrom IS NOT NULL)
        BEGIN
            SET @ShadowStart = CONVERT(DATETIMEOFFSET(0), CAST(@ShadowFrom AS DATETIME2(0)) AT TIME ZONE 'Central Standard Time');

            IF (@FirstLive IS NULL OR @FirstLive < @ShadowStart)
                BEGIN
                    SET @FirstLive = @ShadowStart;
                END
        END

    CREATE TABLE #Result
    (
        Seq        INT           IDENTITY(1, 1) NOT NULL,
        TablePair  NVARCHAR(128) COLLATE DATABASE_DEFAULT NOT NULL,
        Issue      VARCHAR(16)   NOT NULL,
        KeyValues  NVARCHAR(512) COLLATE DATABASE_DEFAULT NULL,
        ColumnName NVARCHAR(128) COLLATE DATABASE_DEFAULT NULL,
        ArmValue   NVARCHAR(256) COLLATE DATABASE_DEFAULT NULL,
        MakoValue  NVARCHAR(256) COLLATE DATABASE_DEFAULT NULL,
        DayBlock   VARCHAR(16)   NULL
    );

    IF (@lo IS NULL)
        BEGIN
            INSERT INTO #Result (TablePair, Issue, KeyValues)
                VALUES (N'(all)', 'SUMMARY', N'(arm holds no rows - nothing compared)');

            SELECT r.TablePair, r.Issue, r.KeyValues, r.ColumnName, r.ArmValue, r.MakoValue, r.DayBlock
                FROM #Result AS r;

            RETURN;
        END

    -- ---- Mako rows of sources 1, 4, 5 in the window (one read) --------------------------------
    CREATE TABLE #Mako
    (
        Src           TINYINT           NOT NULL,
        ReportDate    DATE              NULL,
        ReportHour    INT               NULL,
        VintageAt     DATETIMEOFFSET(0) NULL,
        IsDLP         BIT               NOT NULL,
        GroupName     VARCHAR(150)      COLLATE DATABASE_DEFAULT NOT NULL,
        CategoryName  VARCHAR(150)      COLLATE DATABASE_DEFAULT NOT NULL,
        OperationName VARCHAR(150)      COLLATE DATABASE_DEFAULT NOT NULL,
        CategoryDate  DATE              NULL,
        Value         FLOAT             NULL
    );

    EXEC sp_executesql
        N'SELECT @n = COUNT(*)
              FROM Mako.sys.columns AS c
              WHERE c.object_id = OBJECT_ID(N''Mako.vendor.Operations_Forecast'')
                AND c.name IN (N''ReportDate'', N''ReportHour'', N''VintageAt'', N''IsDLP'');',
        N'@n INT OUTPUT',
        @n = @HasNew OUTPUT;

    SET @rd = N'CASE WHEN L.API_Param LIKE ''[0-9][0-9]/%'' THEN TRY_CONVERT(DATE, LEFT(L.API_Param, 10), 101) ELSE TRY_CONVERT(DATE, LEFT(L.API_Param, 10), 23) END';
    SET @rh = N'CASE WHEN L.API_Param LIKE ''% %'' THEN TRY_CAST(RIGHT(L.API_Param, LEN(L.API_Param) - CHARINDEX('' '', L.API_Param)) AS INT) END';
    SET @va = N'CONVERT(DATETIMEOFFSET(0), L.RecordDate AT TIME ZONE ''Central Standard Time'')';
    SET @dlp = N'CAST(0 AS BIT)';

    IF (@HasNew = 4)
        BEGIN
            SET @rd = N'COALESCE(D.ReportDate, ' + @rd + N')';
            SET @rh = N'COALESCE(CAST(D.ReportHour AS INT), ' + @rh + N')';
            SET @va = N'COALESCE(D.VintageAt, ' + @va + N')';
            SET @dlp = N'CAST(ISNULL(D.IsDLP, 0) AS BIT)';
        END

    SET @sql = N'
INSERT INTO #Mako (Src, ReportDate, ReportHour, VintageAt, IsDLP, GroupName, CategoryName, OperationName, CategoryDate, Value)
    SELECT x.Src, x.ReportDate, x.ReportHour, x.VintageAt, x.IsDLP, x.GroupName, x.CategoryName, x.OperationName, x.CategoryDate, x.Value
        FROM (
            SELECT CASE S.Name
                       WHEN ''SoCalGas Daily Operations'' THEN 1
                       WHEN ''SoCalGas Daily Operations (Hourly)'' THEN 4
                       ELSE 5
                   END AS Src,
                   ' + @rd + N' AS ReportDate,
                   ' + @rh + N' AS ReportHour,
                   ' + @va + N' AS VintageAt,
                   ' + @dlp + N' AS IsDLP,
                   G.Name AS GroupName, C.Name AS CategoryName, O.Name AS OperationName,
                   D.CategoryDate, CAST(D.OperationValue AS FLOAT) AS Value
                FROM Mako.vendor.Operations_Forecast AS D
                    JOIN Mako.vendor.Operations_Forecast_Source AS S
                        ON S.Id = D.SourceId
                    JOIN Mako.vendor.Operations_Forecast_Group AS G
                        ON G.Id = D.GroupId
                    JOIN Mako.vendor.Operations_Forecast_Category AS C
                        ON C.Id = D.CategoryId
                    JOIN Mako.vendor.Operations_Forecast_Operation AS O
                        ON O.Id = D.OperationId
                    LEFT JOIN Mako.vendor.API_Info_Log AS L
                        ON L.Id = D.API_Log_Id
                WHERE S.Name IN (''SoCalGas Daily Operations'', ''SoCalGas Daily Operations (Hourly)'', ''SoCalGas Maintenance Impact'')
        ) AS x
        WHERE x.ReportDate BETWEEN @lo AND @hi;';

    EXEC sp_executesql @sql, N'@lo DATE, @hi DATE', @lo = @lo, @hi = @hi;

    -- ---- arm rows in the window (the views) --------------------------------------------------
    CREATE TABLE #A1
    (
        ReportDate    DATE         NOT NULL,
        GroupName     VARCHAR(150) COLLATE DATABASE_DEFAULT NOT NULL,
        CategoryName  VARCHAR(150) COLLATE DATABASE_DEFAULT NOT NULL,
        OperationName VARCHAR(150) COLLATE DATABASE_DEFAULT NOT NULL,
        CategoryDate  DATE         NOT NULL,
        Value         FLOAT        NULL
    );

    CREATE TABLE #A4
    (
        ReportDate    DATE              NOT NULL,
        VersionSeq    SMALLINT          NOT NULL,
        VintageAt     DATETIMEOFFSET(0) NOT NULL,
        GroupName     VARCHAR(150)      COLLATE DATABASE_DEFAULT NOT NULL,
        CategoryName  VARCHAR(150)      COLLATE DATABASE_DEFAULT NOT NULL,
        OperationName VARCHAR(150)      COLLATE DATABASE_DEFAULT NOT NULL,
        CategoryDate  DATE              NOT NULL,
        Value         FLOAT             NULL
    );

    CREATE TABLE #A5
    (
        ReportDate    DATE         NOT NULL,
        GroupName     VARCHAR(150) COLLATE DATABASE_DEFAULT NOT NULL,
        CategoryName  VARCHAR(150) COLLATE DATABASE_DEFAULT NOT NULL,
        OperationName VARCHAR(150) COLLATE DATABASE_DEFAULT NOT NULL,
        CategoryDate  DATE         NOT NULL,
        Value         FLOAT        NULL
    );

    INSERT INTO #A1 (ReportDate, GroupName, CategoryName, OperationName, CategoryDate, Value)
        SELECT v.ReportDate, v.GroupName, v.CategoryName, v.OperationName, v.CategoryDate, v.OperationValue
            FROM arm.vw_Mako_DailyOpsLatest AS v
            WHERE v.ReportDate BETWEEN @lo AND @hi;

    INSERT INTO #A4 (ReportDate, VersionSeq, VintageAt, GroupName, CategoryName, OperationName, CategoryDate, Value)
        SELECT v.ReportDate, v.VersionSeq, v.VintageAt, v.GroupName, v.CategoryName, v.OperationName, v.CategoryDate, v.OperationValue
            FROM arm.vw_Mako_DailyOpsVersions AS v
            WHERE v.ReportDate BETWEEN @lo AND @hi;

    INSERT INTO #A5 (ReportDate, GroupName, CategoryName, OperationName, CategoryDate, Value)
        SELECT v.ReportDate, v.GroupName, v.CategoryName, v.OperationName, v.CategoryDate, v.OperationValue
            FROM arm.vw_Mako_MaintenanceVintage AS v
            WHERE v.ReportDate BETWEEN @lo AND @hi;

    -- ---- legacy Daily Operations vintages (sources 1 and 4) and their best arm match ----------
    -- A legacy vintage matches an arm version of its page when every legacy cell has an equal
    -- arm cell (the legacy skipped blank cells; arm's view emits only non-NULL cells).
    CREATE TABLE #LV
    (
        VKey       INT               NOT NULL PRIMARY KEY,
        Src        TINYINT           NOT NULL,
        ReportDate DATE              NOT NULL,
        ReportHour INT               NULL,
        VintageAt  DATETIMEOFFSET(0) NULL,
        PageDate   DATE              NULL,
        Cells      INT               NOT NULL,
        Matched    BIT               NOT NULL DEFAULT (0),
        Class      VARCHAR(16)       NULL
    );

    CREATE TABLE #LC
    (
        VKey          INT          NOT NULL,
        GroupName     VARCHAR(150) COLLATE DATABASE_DEFAULT NOT NULL,
        CategoryName  VARCHAR(150) COLLATE DATABASE_DEFAULT NOT NULL,
        OperationName VARCHAR(150) COLLATE DATABASE_DEFAULT NOT NULL,
        CategoryDate  DATE         NULL,
        Value         FLOAT        NULL
    );

    INSERT INTO #LV (VKey, Src, ReportDate, ReportHour, VintageAt, PageDate, Cells)
        SELECT DENSE_RANK() OVER (ORDER BY m.Src, m.ReportDate, m.ReportHour, m.VintageAt),
               m.Src, m.ReportDate, m.ReportHour, m.VintageAt,
               CASE
                   WHEN m.Src = 1 THEN m.ReportDate
                   ELSE MAX(CASE WHEN m.CategoryName = 'Estimate (Dth)' THEN m.CategoryDate END)
               END,
               COUNT(*)
            FROM #Mako AS m
            WHERE m.Src IN (1, 4)
              AND m.IsDLP = 0
            GROUP BY m.Src, m.ReportDate, m.ReportHour, m.VintageAt;

    INSERT INTO #LC (VKey, GroupName, CategoryName, OperationName, CategoryDate, Value)
        SELECT v.VKey, m.GroupName, m.CategoryName, m.OperationName, m.CategoryDate, m.Value
            FROM #Mako AS m
                JOIN #LV AS v
                    ON  v.Src = m.Src
                    AND v.ReportDate = m.ReportDate
                    AND ISNULL(v.ReportHour, -1) = ISNULL(m.ReportHour, -1)
                    AND ISNULL(v.VintageAt, '0001-01-01') = ISNULL(m.VintageAt, '0001-01-01')
            WHERE m.IsDLP = 0;

    UPDATE v
        SET v.Matched = 1
        FROM #LV AS v
        WHERE EXISTS (
                SELECT 1
                    FROM #LC AS l
                        JOIN #A4 AS a
                            ON  a.ReportDate = v.PageDate
                            AND a.GroupName = l.GroupName
                            AND a.CategoryName = l.CategoryName
                            AND a.OperationName = l.OperationName
                            AND a.CategoryDate = l.CategoryDate
                            AND ABS(a.Value - l.Value) <= 1E-6 * ABS(a.Value)
                    WHERE l.VKey = v.VKey
                    GROUP BY a.VersionSeq
                    HAVING COUNT(*) = v.Cells
              );

    UPDATE v
        SET v.Class = CASE
                          WHEN v.Matched = 1 AND v.Src = 4 AND v.PageDate <> v.ReportDate THEN 'CENTRAL_LABEL'
                          WHEN v.Matched = 1 THEN 'MATCHED'
                          WHEN NOT EXISTS (
                                   SELECT 1
                                       FROM #A4 AS a
                                       WHERE a.ReportDate = v.PageDate
                               ) THEN 'BEFORE_ARM'
                          WHEN @FirstLive IS NULL OR v.VintageAt < @FirstLive THEN 'BEFORE_ARM'
                          WHEN v.Src = 1 AND @ShadowFrom IS NOT NULL AND v.ReportDate = @ShadowFrom THEN 'FIRST_SHADOW_DAY'
                          ELSE 'CAPTURE_MISS'
                      END
        FROM #LV AS v;

    -- =====================================================================================
    -- Pair DailyOpsLatest (source 1)
    -- =====================================================================================
    IF (@TablePair IS NULL OR @TablePair = N'DailyOpsLatest')
        BEGIN
            CREATE TABLE #D1
            (
                Issue     VARCHAR(16)   NOT NULL,
                KeyDate   DATE          NOT NULL,
                KeyValues NVARCHAR(512) COLLATE DATABASE_DEFAULT NOT NULL,
                ArmValue  FLOAT         NULL,
                MakoValue FLOAT         NULL,
                IsDLP     BIT           NULL,
                Class     VARCHAR(16)   NULL
            );

            INSERT INTO #D1 (Issue, KeyDate, KeyValues, ArmValue)
                SELECT 'MISSING_IN_MAKO', a.ReportDate,
                       CONCAT(CONVERT(CHAR(10), a.ReportDate, 23), N'|', a.GroupName, N'|', a.CategoryName, N'|', a.OperationName, N'|', CONVERT(CHAR(10), a.CategoryDate, 23)),
                       a.Value
                    FROM #A1 AS a
                    WHERE NOT EXISTS (
                            SELECT 1
                                FROM #Mako AS m
                                WHERE m.Src = 1
                                  AND m.ReportDate = a.ReportDate
                                  AND m.GroupName = a.GroupName
                                  AND m.CategoryName = a.CategoryName
                                  AND m.OperationName = a.OperationName
                                  AND m.CategoryDate = a.CategoryDate
                          );

            -- Only pages arm holds: legacy pages below the vendor floor stay legacy (S4).
            INSERT INTO #D1 (Issue, KeyDate, KeyValues, MakoValue, IsDLP)
                SELECT 'MISSING_IN_ARM', m.ReportDate,
                       CONCAT(CONVERT(CHAR(10), m.ReportDate, 23), N'|', m.GroupName, N'|', m.CategoryName, N'|', m.OperationName, N'|', CONVERT(CHAR(10), m.CategoryDate, 23)),
                       m.Value, m.IsDLP
                    FROM #Mako AS m
                    WHERE m.Src = 1
                      AND EXISTS (
                            SELECT 1
                                FROM #A1 AS p
                                WHERE p.ReportDate = m.ReportDate
                          )
                      AND NOT EXISTS (
                            SELECT 1
                                FROM #A1 AS a
                                WHERE a.ReportDate = m.ReportDate
                                  AND a.GroupName = m.GroupName
                                  AND a.CategoryName = m.CategoryName
                                  AND a.OperationName = m.OperationName
                                  AND a.CategoryDate = m.CategoryDate
                          );

            INSERT INTO #D1 (Issue, KeyDate, KeyValues, ArmValue, MakoValue, IsDLP, Class)
                SELECT 'VALUE_DIFF', a.ReportDate,
                       CONCAT(CONVERT(CHAR(10), a.ReportDate, 23), N'|', a.GroupName, N'|', a.CategoryName, N'|', a.OperationName, N'|', CONVERT(CHAR(10), a.CategoryDate, 23)),
                       a.Value, m.Value, m.IsDLP,
                       CASE
                           WHEN m.IsDLP = 1 THEN 'DLP'
                           WHEN EXISTS (
                                    SELECT 1
                                        FROM #LV AS v
                                        WHERE v.Src = 1
                                          AND v.ReportDate = m.ReportDate
                                          AND v.Matched = 1
                                ) THEN 'PRE_FINAL'
                           ELSE 'UNMATCHED'
                       END
                    FROM #A1 AS a
                        JOIN #Mako AS m
                            ON  m.Src = 1
                            AND m.ReportDate = a.ReportDate
                            AND m.GroupName = a.GroupName
                            AND m.CategoryName = a.CategoryName
                            AND m.OperationName = a.OperationName
                            AND m.CategoryDate = a.CategoryDate
                    WHERE (a.Value IS NULL AND m.Value IS NOT NULL)
                       OR (a.Value IS NOT NULL AND m.Value IS NULL)
                       OR ABS(a.Value - m.Value) > 1E-6 * ABS(a.Value);

            SELECT @ArmRows = COUNT_BIG(*)
                FROM #A1;

            SELECT @MakoRows = COUNT_BIG(*)
                FROM #Mako
                WHERE Src = 1;

            SELECT @MissMako = SUM(CASE WHEN Issue = 'MISSING_IN_MAKO' THEN 1 ELSE 0 END),
                   @MissArm = SUM(CASE WHEN Issue = 'MISSING_IN_ARM' THEN 1 ELSE 0 END),
                   @Diffs = SUM(CASE WHEN Issue = 'VALUE_DIFF' THEN 1 ELSE 0 END)
                FROM #D1;

            INSERT INTO #Result (TablePair, Issue, KeyValues, ColumnName, ArmValue, MakoValue)
                VALUES (N'DailyOpsLatest', 'SUMMARY',
                        CONCAT(N'page ', CONVERT(CHAR(10), @lo, 23), N'..', CONVERT(CHAR(10), @hi, 23)),
                        N'Mako.vendor.Operations_Forecast source 1',
                        CONCAT(@ArmRows, N' arm row(s)'),
                        CONCAT(@MakoRows, N' Mako row(s); MISSING_IN_MAKO ', ISNULL(@MissMako, 0), N', MISSING_IN_ARM ', ISNULL(@MissArm, 0),
                               N', VALUE_DIFF ', ISNULL(@Diffs, 0)));

            -- G3a: key sets on the legacy pages both hold.
            SELECT @Fail = COUNT_BIG(*)
                FROM #D1 AS d
                WHERE d.Issue IN ('MISSING_IN_MAKO', 'MISSING_IN_ARM')
                  AND EXISTS (
                        SELECT 1
                            FROM #Mako AS m
                            WHERE m.Src = 1
                              AND m.IsDLP = 0
                              AND m.ReportDate = d.KeyDate
                      );

            SELECT @Info = COUNT_BIG(*)
                FROM #LV
                WHERE Src = 1
                  AND Class = 'CAPTURE_MISS';

            INSERT INTO #Result (TablePair, Issue, KeyValues, ColumnName, ArmValue, MakoValue)
                VALUES (N'DailyOpsLatest', 'GATE', N'G3a source 1 key sets identical on the legacy pages arm holds (MISSING_IN_* rows)',
                        CASE WHEN @Fail = 0 THEN N'PASS' ELSE N'FAIL' END, CONCAT(@Fail, N' key(s)'), N'0'),
                       (N'DailyOpsLatest', 'GATE', N'G3b every legacy source-1 vintage equals some arm version of its page (VINTAGE_MISS CAPTURE_MISS)',
                        CASE WHEN @Info = 0 THEN N'PASS' ELSE N'FAIL' END, CONCAT(@Info, N' vintage(s)'), N'0');

            SELECT @Info = COUNT_BIG(*)
                FROM #D1
                WHERE Issue = 'VALUE_DIFF'
                  AND Class = 'DLP';

            INSERT INTO #Result (TablePair, Issue, KeyValues, ColumnName, ArmValue, MakoValue)
                VALUES (N'DailyOpsLatest', 'GATE', N'Merge-written (IsDLP = 1) rows that differ from arm (expected 0 after the switch)',
                        CASE WHEN @Info = 0 THEN N'PASS' ELSE N'FAIL' END, CONCAT(@Info, N' cell(s)'), N'0');

            INSERT INTO #Result (TablePair, Issue, KeyValues, ColumnName, ArmValue, MakoValue, DayBlock)
                SELECT x.Pair, x.Issue, x.KeyValues, NULL, x.ArmValue, x.MakoValue, x.Class
                    FROM (
                        SELECT N'DailyOpsLatest' AS Pair, d.Issue, d.KeyValues,
                               CONVERT(NVARCHAR(256), d.ArmValue, 3) AS ArmValue,
                               CONVERT(NVARCHAR(256), d.MakoValue, 3) AS MakoValue,
                               d.Class,
                               ROW_NUMBER() OVER (PARTITION BY d.Issue ORDER BY d.KeyDate, d.KeyValues) AS rn
                            FROM #D1 AS d
                    ) AS x
                    WHERE x.rn <= @MaxRowsPerIssue;

            INSERT INTO #Result (TablePair, Issue, KeyValues, ColumnName, ArmValue, MakoValue, DayBlock)
                SELECT TOP (@MaxRowsPerIssue) N'DailyOpsLatest', 'VINTAGE_MISS',
                       CONCAT(N'legacy vintage of page ', CONVERT(CHAR(10), v.ReportDate, 23), N' fetched ', CONVERT(NVARCHAR(30), v.VintageAt, 126)),
                       NULL, NULL, CONCAT(v.Cells, N' cell(s)'), v.Class
                    FROM #LV AS v
                    WHERE v.Src = 1
                      AND v.Matched = 0
                    ORDER BY v.ReportDate;
        END

    -- =====================================================================================
    -- Pair DailyOpsVersions (source 4) - G1, G2, and the DLP vintages
    -- =====================================================================================
    IF (@TablePair IS NULL OR @TablePair = N'DailyOpsVersions')
        BEGIN
            SELECT @ArmRows = COUNT_BIG(*)
                FROM #A4;

            SELECT @MakoRows = COUNT_BIG(*)
                FROM #Mako
                WHERE Src = 4;

            -- DLP vintages: every merge-written row has its arm cell, equal.
            SELECT @MissArm = COUNT_BIG(*)
                FROM #Mako AS m
                WHERE m.Src = 4
                  AND m.IsDLP = 1
                  AND NOT EXISTS (
                        SELECT 1
                            FROM #A4 AS a
                            WHERE a.ReportDate = m.ReportDate
                              AND a.VintageAt = m.VintageAt
                              AND a.GroupName = m.GroupName
                              AND a.CategoryName = m.CategoryName
                              AND a.OperationName = m.OperationName
                              AND a.CategoryDate = m.CategoryDate
                              AND (a.Value = m.Value OR ABS(a.Value - m.Value) <= 1E-6 * ABS(a.Value))
                      );

            -- Arm versions newer than the newest legacy vintage in the window that Mako lacks.
            SELECT @MissMako = COUNT_BIG(*)
                FROM #A4 AS a
                WHERE a.VintageAt > ISNULL((
                          SELECT MAX(m.VintageAt)
                              FROM #Mako AS m
                              WHERE m.Src = 4
                                AND m.IsDLP = 0
                      ), '0001-01-01')
                  AND NOT EXISTS (
                        SELECT 1
                            FROM #Mako AS m
                            WHERE m.Src = 4
                              AND m.IsDLP = 1
                              AND m.ReportDate = a.ReportDate
                              AND m.VintageAt = a.VintageAt
                      );

            SELECT @Versions = COUNT_BIG(*)
                FROM (
                    SELECT DISTINCT a.ReportDate, a.VersionSeq
                        FROM #A4 AS a
                ) AS d;

            INSERT INTO #Result (TablePair, Issue, KeyValues, ColumnName, ArmValue, MakoValue)
                VALUES (N'DailyOpsVersions', 'SUMMARY',
                        CONCAT(N'page ', CONVERT(CHAR(10), @lo, 23), N'..', CONVERT(CHAR(10), @hi, 23)),
                        N'Mako.vendor.Operations_Forecast source 4',
                        CONCAT(@ArmRows, N' arm row(s), ', @Versions, N' version(s)'),
                        CONCAT(@MakoRows, N' Mako row(s); DLP rows without an equal arm cell ', @MissArm,
                               N'; arm cells above the legacy floor missing in Mako ', @MissMako));

            -- G1
            SELECT @Fail = COUNT_BIG(*)
                FROM #LV
                WHERE Src = 4
                  AND Class = 'CAPTURE_MISS';

            SELECT @Info = COUNT_BIG(*)
                FROM #LV
                WHERE Src = 4
                  AND Class = 'CENTRAL_LABEL';

            INSERT INTO #Result (TablePair, Issue, KeyValues, ColumnName, ArmValue, MakoValue)
                VALUES (N'DailyOpsVersions', 'GATE', N'G1 every legacy source-4 vintage fetched in the shadow equals some arm version of its page',
                        CASE WHEN @Fail = 0 THEN N'PASS' ELSE N'FAIL' END, CONCAT(@Fail, N' CAPTURE_MISS vintage(s)'), N'0'),
                       (N'DailyOpsVersions', 'GATE', N'G1 legacy vintages whose Central label is not the page they hold (classified)',
                        N'INFO', CONCAT(@Info, N' vintage(s)'), NULL);

            -- G2: each page's latest version stamped at or after 20:00 PT on its own day.
            SELECT @Fail = COUNT_BIG(*)
                FROM arm.DailyOpsVersion AS v
                WHERE v.EstimateDate BETWEEN @lo AND @hi
                  AND v.EstimateDate < CAST(SYSDATETIMEOFFSET() AT TIME ZONE 'Pacific Standard Time' AS DATE)
                  AND v.VersionSeq = (
                        SELECT MAX(l.VersionSeq)
                            FROM arm.DailyOpsVersion AS l
                            WHERE l.EstimateDate = v.EstimateDate
                      )
                  AND (   v.LastUpdatedAt IS NULL
                       OR CAST(v.LastUpdatedAt AT TIME ZONE 'Pacific Standard Time' AS DATETIME2(0))
                            < DATEADD(HOUR, 20, CAST(v.EstimateDate AS DATETIME2(0))));

            INSERT INTO #Result (TablePair, Issue, KeyValues, ColumnName, ArmValue, MakoValue)
                VALUES (N'DailyOpsVersions', 'GATE', N'G2 every past page''s latest version is stamped >= 20:00 PT on its day (or an E+1 republish)',
                        CASE WHEN @Fail = 0 THEN N'PASS' ELSE N'FAIL' END, CONCAT(@Fail, N' page(s)'), N'0');

            INSERT INTO #Result (TablePair, Issue, KeyValues, ColumnName, ArmValue, MakoValue)
                VALUES (N'DailyOpsVersions', 'GATE', N'Merge-written (IsDLP = 1) rows without an equal arm cell (expected 0 after the switch)',
                        CASE WHEN @MissArm = 0 THEN N'PASS' ELSE N'FAIL' END, CONCAT(@MissArm, N' cell(s)'), N'0');

            INSERT INTO #Result (TablePair, Issue, KeyValues, ColumnName, ArmValue, MakoValue, DayBlock)
                SELECT TOP (@MaxRowsPerIssue) N'DailyOpsVersions', 'VINTAGE_MISS',
                       CONCAT(N'legacy vintage ', CONVERT(CHAR(10), v.ReportDate, 23), N' ', RIGHT(CONCAT(N'0', v.ReportHour), 2),
                              N' (page ', ISNULL(CONVERT(NVARCHAR(10), v.PageDate, 23), N'?'), N') fetched ', CONVERT(NVARCHAR(30), v.VintageAt, 126)),
                       NULL, NULL, CONCAT(v.Cells, N' cell(s)'), v.Class
                    FROM #LV AS v
                    WHERE v.Src = 4
                      AND v.Matched = 0
                    ORDER BY v.ReportDate, v.ReportHour;
        END

    -- =====================================================================================
    -- Pair MaintenanceVintage (source 5) - G4 and the DLP vintages
    -- =====================================================================================
    IF (@TablePair IS NULL OR @TablePair = N'MaintenanceVintage')
        BEGIN
            CREATE TABLE #D5
            (
                Issue     VARCHAR(16)   NOT NULL,
                KeyDate   DATE          NOT NULL,
                KeyValues NVARCHAR(512) COLLATE DATABASE_DEFAULT NOT NULL,
                ArmValue  FLOAT         NULL,
                MakoValue FLOAT         NULL,
                Class     VARCHAR(16)   NULL
            );

            -- The arm state at each legacy day's first W read (G4).
            CREATE TABLE #G4Arm
            (
                ReportDate    DATE              NOT NULL,
                FirstReadAt   DATETIMEOFFSET(0) NOT NULL,
                LastPublished DATETIMEOFFSET(0) NULL,
                GroupName     VARCHAR(150)      COLLATE DATABASE_DEFAULT NOT NULL,
                CategoryName  VARCHAR(150)      COLLATE DATABASE_DEFAULT NOT NULL,
                OperationName VARCHAR(150)      COLLATE DATABASE_DEFAULT NOT NULL,
                CategoryDate  DATE              NOT NULL,
                Value         FLOAT             NULL
            );

            INSERT INTO #G4Arm (ReportDate, FirstReadAt, LastPublished, GroupName, CategoryName, OperationName, CategoryDate, Value)
                SELECT f.ReportDay, f.ReadAt, f.LastPublishedAt, p.MakoGroup, x.CategoryName, p.MakoOperation, c.FlowDate, x.Value
                    FROM (
                        SELECT r.ReportDay, r.ReadAt, r.LastPublishedAt,
                               ROW_NUMBER() OVER (PARTITION BY r.ReportDay ORDER BY r.ReadAt) AS rn
                            FROM arm.LedgerRead AS r
                            WHERE r.ReadKind = 'W'
                              AND r.ReportDay BETWEEN @lo AND @hi
                    ) AS f
                        JOIN arm.LedgerCapacity AS c
                            ON  c.FlowDate BETWEEN f.ReportDay AND DATEADD(DAY, 89, f.ReportDay)
                            AND c.ValidFrom <= f.ReadAt
                            AND (c.ValidTo IS NULL OR c.ValidTo > f.ReadAt)
                        JOIN arm.MaintenancePoint AS p
                            ON  p.PointNo = c.PointNo
                            AND p.IsHeader = 0
                            AND p.MakoGroup IS NOT NULL
                        CROSS APPLY (
                            VALUES (CAST('Available Firm Operating Capacity (Dth)' AS VARCHAR(150)), CAST(c.AvailableFirmCapacity AS FLOAT)),
                                   (CAST('Capacity Reduction (Dth)' AS VARCHAR(150)),
                                    CASE WHEN c.CapacityReduction > 0 THEN -CAST(c.CapacityReduction AS FLOAT) END)
                        ) AS x (CategoryName, Value)
                    WHERE f.rn = 1
                      AND x.Value IS NOT NULL
                      AND EXISTS (
                            SELECT 1
                                FROM #Mako AS m
                                WHERE m.Src = 5
                                  AND m.IsDLP = 0
                                  AND m.ReportDate = f.ReportDay
                          );

            INSERT INTO #D5 (Issue, KeyDate, KeyValues, ArmValue, Class)
                SELECT 'MISSING_IN_MAKO', a.ReportDate,
                       CONCAT(CONVERT(CHAR(10), a.ReportDate, 23), N'|', a.GroupName, N'|', a.CategoryName, N'|', a.OperationName, N'|', CONVERT(CHAR(10), a.CategoryDate, 23)),
                       a.Value, 'G4'
                    FROM #G4Arm AS a
                    WHERE NOT EXISTS (
                            SELECT 1
                                FROM #Mako AS m
                                WHERE m.Src = 5
                                  AND m.IsDLP = 0
                                  AND m.ReportDate = a.ReportDate
                                  AND m.GroupName = a.GroupName
                                  AND m.CategoryName = a.CategoryName
                                  AND m.OperationName = a.OperationName
                                  AND m.CategoryDate = a.CategoryDate
                          );

            INSERT INTO #D5 (Issue, KeyDate, KeyValues, MakoValue, Class)
                SELECT 'MISSING_IN_ARM', m.ReportDate,
                       CONCAT(CONVERT(CHAR(10), m.ReportDate, 23), N'|', m.GroupName, N'|', m.CategoryName, N'|', m.OperationName, N'|', CONVERT(CHAR(10), m.CategoryDate, 23)),
                       m.Value, 'G4'
                    FROM #Mako AS m
                    WHERE m.Src = 5
                      AND m.IsDLP = 0
                      AND EXISTS (
                            SELECT 1
                                FROM #G4Arm AS d
                                WHERE d.ReportDate = m.ReportDate
                          )
                      AND NOT EXISTS (
                            SELECT 1
                                FROM #G4Arm AS a
                                WHERE a.ReportDate = m.ReportDate
                                  AND a.GroupName = m.GroupName
                                  AND a.CategoryName = m.CategoryName
                                  AND a.OperationName = m.OperationName
                                  AND a.CategoryDate = m.CategoryDate
                          );

            INSERT INTO #D5 (Issue, KeyDate, KeyValues, ArmValue, MakoValue, Class)
                SELECT 'VALUE_DIFF', a.ReportDate,
                       CONCAT(CONVERT(CHAR(10), a.ReportDate, 23), N'|', a.GroupName, N'|', a.CategoryName, N'|', a.OperationName, N'|', CONVERT(CHAR(10), a.CategoryDate, 23)),
                       a.Value, m.Value,
                       CASE WHEN a.LastPublished > m.VintageAt THEN 'LP_MOVED' ELSE 'UNEXPLAINED' END
                    FROM #G4Arm AS a
                        JOIN #Mako AS m
                            ON  m.Src = 5
                            AND m.IsDLP = 0
                            AND m.ReportDate = a.ReportDate
                            AND m.GroupName = a.GroupName
                            AND m.CategoryName = a.CategoryName
                            AND m.OperationName = a.OperationName
                            AND m.CategoryDate = a.CategoryDate
                    WHERE ABS(a.Value - m.Value) > 1E-6 * ABS(a.Value)
                       OR (a.Value = 0 AND m.Value <> 0);

            -- DLP vintages (after the switch): the view against the merge-written rows.
            INSERT INTO #D5 (Issue, KeyDate, KeyValues, ArmValue, Class)
                SELECT 'MISSING_IN_MAKO', a.ReportDate,
                       CONCAT(CONVERT(CHAR(10), a.ReportDate, 23), N'|', a.GroupName, N'|', a.CategoryName, N'|', a.OperationName, N'|', CONVERT(CHAR(10), a.CategoryDate, 23)),
                       a.Value, 'DLP'
                    FROM #A5 AS a
                    WHERE EXISTS (
                            SELECT 1
                                FROM #Mako AS d
                                WHERE d.Src = 5
                                  AND d.IsDLP = 1
                                  AND d.ReportDate = a.ReportDate
                          )
                      AND NOT EXISTS (
                            SELECT 1
                                FROM #Mako AS m
                                WHERE m.Src = 5
                                  AND m.IsDLP = 1
                                  AND m.ReportDate = a.ReportDate
                                  AND m.GroupName = a.GroupName
                                  AND m.CategoryName = a.CategoryName
                                  AND m.OperationName = a.OperationName
                                  AND m.CategoryDate = a.CategoryDate
                          );

            INSERT INTO #D5 (Issue, KeyDate, KeyValues, MakoValue, Class)
                SELECT 'MISSING_IN_ARM', m.ReportDate,
                       CONCAT(CONVERT(CHAR(10), m.ReportDate, 23), N'|', m.GroupName, N'|', m.CategoryName, N'|', m.OperationName, N'|', CONVERT(CHAR(10), m.CategoryDate, 23)),
                       m.Value, 'DLP'
                    FROM #Mako AS m
                    WHERE m.Src = 5
                      AND m.IsDLP = 1
                      AND NOT EXISTS (
                            SELECT 1
                                FROM #A5 AS a
                                WHERE a.ReportDate = m.ReportDate
                                  AND a.GroupName = m.GroupName
                                  AND a.CategoryName = m.CategoryName
                                  AND a.OperationName = m.OperationName
                                  AND a.CategoryDate = m.CategoryDate
                          );

            INSERT INTO #D5 (Issue, KeyDate, KeyValues, ArmValue, MakoValue, Class)
                SELECT 'VALUE_DIFF', a.ReportDate,
                       CONCAT(CONVERT(CHAR(10), a.ReportDate, 23), N'|', a.GroupName, N'|', a.CategoryName, N'|', a.OperationName, N'|', CONVERT(CHAR(10), a.CategoryDate, 23)),
                       a.Value, m.Value, 'DLP'
                    FROM #A5 AS a
                        JOIN #Mako AS m
                            ON  m.Src = 5
                            AND m.IsDLP = 1
                            AND m.ReportDate = a.ReportDate
                            AND m.GroupName = a.GroupName
                            AND m.CategoryName = a.CategoryName
                            AND m.OperationName = a.OperationName
                            AND m.CategoryDate = a.CategoryDate
                    WHERE ABS(a.Value - m.Value) > 1E-6 * ABS(a.Value)
                       OR (a.Value = 0 AND m.Value <> 0);

            SELECT @ArmRows = COUNT_BIG(*)
                FROM #A5;

            SELECT @MakoRows = COUNT_BIG(*)
                FROM #Mako
                WHERE Src = 5;

            SELECT @Versions = COUNT(DISTINCT g.ReportDate)
                FROM #G4Arm AS g;

            INSERT INTO #Result (TablePair, Issue, KeyValues, ColumnName, ArmValue, MakoValue)
                SELECT N'MaintenanceVintage', 'SUMMARY',
                       CONCAT(N'report day ', CONVERT(CHAR(10), @lo, 23), N'..', CONVERT(CHAR(10), @hi, 23)),
                       N'Mako.vendor.Operations_Forecast source 5',
                       CONCAT(@ArmRows, N' arm vintage row(s), ', @Versions, N' legacy day(s) with a first W read'),
                       CONCAT(@MakoRows, N' Mako row(s); G4 MISSING ', ISNULL(SUM(CASE WHEN d.Class = 'G4' THEN 1 ELSE 0 END), 0),
                              N', LP_MOVED ', ISNULL(SUM(CASE WHEN d.Class = 'LP_MOVED' THEN 1 ELSE 0 END), 0),
                              N', UNEXPLAINED ', ISNULL(SUM(CASE WHEN d.Class = 'UNEXPLAINED' THEN 1 ELSE 0 END), 0),
                              N', DLP ', ISNULL(SUM(CASE WHEN d.Class = 'DLP' THEN 1 ELSE 0 END), 0))
                    FROM #D5 AS d;

            SELECT @Fail = COUNT_BIG(*)
                FROM #D5
                WHERE Class = 'G4';

            SELECT @Info = COUNT_BIG(*)
                FROM #D5
                WHERE Class = 'UNEXPLAINED';

            INSERT INTO #Result (TablePair, Issue, KeyValues, ColumnName, ArmValue, MakoValue)
                VALUES (N'MaintenanceVintage', 'GATE', N'G4 key sets: legacy vintage vs arm at the day''s first W read',
                        CASE WHEN @Fail = 0 THEN N'PASS' ELSE N'FAIL' END, CONCAT(@Fail, N' key(s)'), N'0'),
                       (N'MaintenanceVintage', 'GATE', N'G4 values differ only where Last Published moved after the legacy read',
                        CASE WHEN @Info = 0 THEN N'PASS' ELSE N'FAIL' END, CONCAT(@Info, N' UNEXPLAINED cell(s)'), N'0');

            SELECT @Fail = COUNT_BIG(*)
                FROM #D5
                WHERE Class = 'DLP';

            INSERT INTO #Result (TablePair, Issue, KeyValues, ColumnName, ArmValue, MakoValue)
                VALUES (N'MaintenanceVintage', 'GATE', N'Merge-written (IsDLP = 1) vintages identical to arm.vw_Mako_MaintenanceVintage (expected 0 after the switch)',
                        CASE WHEN @Fail = 0 THEN N'PASS' ELSE N'FAIL' END, CONCAT(@Fail, N' difference(s)'), N'0');

            INSERT INTO #Result (TablePair, Issue, KeyValues, ColumnName, ArmValue, MakoValue, DayBlock)
                SELECT x.Pair, x.Issue, x.KeyValues, NULL, x.ArmValue, x.MakoValue, x.Class
                    FROM (
                        SELECT N'MaintenanceVintage' AS Pair, d.Issue, d.KeyValues,
                               CONVERT(NVARCHAR(256), d.ArmValue, 3) AS ArmValue,
                               CONVERT(NVARCHAR(256), d.MakoValue, 3) AS MakoValue,
                               d.Class,
                               ROW_NUMBER() OVER (PARTITION BY d.Issue ORDER BY d.KeyDate, d.KeyValues) AS rn
                            FROM #D5 AS d
                    ) AS x
                    WHERE x.rn <= @MaxRowsPerIssue;
        END

    SELECT r.TablePair, r.Issue, r.KeyValues, r.ColumnName, r.ArmValue, r.MakoValue, r.DayBlock
        FROM #Result AS r
        ORDER BY r.TablePair,
                 CASE r.Issue
                     WHEN 'SUMMARY' THEN 0
                     WHEN 'GATE' THEN 1
                     WHEN 'VINTAGE_MISS' THEN 2
                     ELSE 3
                 END,
                 r.Issue,
                 r.Seq;
END
GO
