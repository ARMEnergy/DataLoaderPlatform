USE [PGE];
GO

-- =====================================================================================
-- PGE 004 - arm.usp_CompareArmToMako (design P9, §8.4, §10 steps 5 and 9)
--
-- WHERE IT RUNS    ARMH-OPSDB01 / database PGE. The proc READS Mako; it never writes it. Every
--                  Mako reference is dynamic SQL, so it compiles whatever Mako's shape (before SH1
--                  ReportDate comes from vendor.API_Info_Log.API_Param, yyyy-MM-dd for sources
--                  6-9; after SH1 from the table, falling back to the log for a row SH2 has not
--                  reached).
-- WHAT IT CHANGES  CREATE OR ALTER of arm.usp_CompareArmToMako. Nothing else.
-- ORDER (§10)      Step 2, after 003. Daily in the >= 14-day shadow (gates below) and after the
--                  switch (step 9). Dropped later with the legacy objects (step 12).
-- RE-RUNNABLE      Yes. REVERT: DROP PROCEDURE arm.usp_CompareArmToMako.
--
-- R4: the arm side is arm.vw_Mako_Actual / arm.vw_Mako_Forecast (003), exactly what the merge
-- writes; for G-F1 the STORED forecast values (placeholders included) from arm.ForecastValue.
--   Actual    sources 7 and 9, key (source, gas day, group, operation); only gas days Mako holds
--   Forecast  sources 6 and 8, key (source, issue day, group, operation, gas day)
-- Values compare as FLOAT with a relative tolerance of 1e-6 (legacy values went through single
-- precision; temperatures carry real noise until PG-H1, e.g. 48.29999924).
--
-- Output: (TablePair, Issue, KeyValues, ColumnName, ArmValue, MakoValue, DayBlock), the shape of
-- arm.usp_CompareArmToDbo plus DayBlock = the class:
--   MISSING_IN_ARM   PLACEHOLDER (arm holds the cell as a placeholder and the legacy value is 0),
--                    TEMPLATE (the legacy Balancing Gas / PG&E Total Gas in Storage row the mirror
--                    removes, PG4), DLP (a merge-written row arm does not emit), UNEXPLAINED
--   MISSING_IN_MAKO  TEMPLATE (an Inventory row the legacy rendered before 2026-09-14),
--                    UNEXPLAINED
--   VALUE_DIFF       LEGACY_ZERO (legacy 0, arm a real value), PLACEHOLDER (arm placeholder, legacy
--                    non-zero: a real difference), REVISED (arm changed the row after inserting it),
--                    LATER_PLAN (forecast: the legacy 08:05 PT read vs arm's latest plan), DLP,
--                    UNEXPLAINED
--   GATE             G-A1, G-A2, G-F1, G-K (§10 step 5); ColumnName = PASS / FAIL / INFO
--   VINTAGE_MISS     a legacy forecast vintage no arm version matches (G-F1): CAPTURE_MISS fails;
--                    BEFORE_ARM (issued before arm's first forecast version) does not
--   LEGACY_ZERO_DAY  one row per gas day with a LEGACY_ZERO cell (G-A2: must be a subset of the
--                    57 days of §13a item 4)
-- Parameters: @Date / @DateTo window on gas day / issue day (both NULL = arm's own MIN..MAX);
--             @TablePair Actual | Forecast | NULL.
-- =====================================================================================

CREATE OR ALTER PROCEDURE arm.usp_CompareArmToMako
    @Date            DATE    = NULL,
    @DateTo          DATE    = NULL,
    @TablePair       SYSNAME = NULL,
    @MaxRowsPerIssue INT     = 1000
AS
BEGIN
    SET NOCOUNT ON;

    DECLARE @sql        NVARCHAR(MAX),
            @HasNew     INT,
            @rd         NVARCHAR(1000),
            @va         NVARCHAR(1000),
            @dlp        NVARCHAR(200),
            @lo         DATE,
            @hi         DATE,
            @FirstFc    DATETIMEOFFSET(0),
            @n          BIGINT,
            @Fail       BIGINT,
            @Info       BIGINT;

    IF (@TablePair IS NOT NULL AND @TablePair NOT IN (N'Actual', N'Forecast'))
        BEGIN
            THROW 51610, N'arm.usp_CompareArmToMako: @TablePair must be Actual, Forecast or NULL.', 1;
        END

    IF (@Date IS NULL AND @DateTo IS NOT NULL)
        BEGIN
            THROW 51610, N'arm.usp_CompareArmToMako: @DateTo needs @Date.', 1;
        END

    IF (@MaxRowsPerIssue IS NULL OR @MaxRowsPerIssue < 1)
        BEGIN
            SET @MaxRowsPerIssue = 1000;
        END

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
                    SELECT a.GasDay AS D
                        FROM arm.ActualValue AS a
                    UNION ALL
                    SELECT v.IssueDate
                        FROM arm.ForecastVersion AS v
                ) AS x;
        END

    SELECT @FirstFc = MIN(v.FirstSeenAt)
        FROM arm.ForecastVersion AS v;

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

    -- ---- Mako rows of sources 6-9 in the window (one read) ----------------------------------
    CREATE TABLE #Mako
    (
        Src           TINYINT           NOT NULL,
        ReportDate    DATE              NULL,
        VintageAt     DATETIMEOFFSET(0) NULL,
        IsDLP         BIT               NOT NULL,
        GroupName     VARCHAR(150)      COLLATE DATABASE_DEFAULT NOT NULL,
        OperationName VARCHAR(150)      COLLATE DATABASE_DEFAULT NOT NULL,
        CategoryDate  DATE              NULL,
        Value         FLOAT             NULL
    );

    EXEC sp_executesql
        N'SELECT @n = COUNT(*)
              FROM Mako.sys.columns AS c
              WHERE c.object_id = OBJECT_ID(N''Mako.vendor.Operations_Forecast'')
                AND c.name IN (N''ReportDate'', N''VintageAt'', N''IsDLP'');',
        N'@n INT OUTPUT',
        @n = @HasNew OUTPUT;

    SET @rd = N'TRY_CONVERT(DATE, LEFT(L.API_Param, 10), 23)';
    SET @va = N'CONVERT(DATETIMEOFFSET(0), L.RecordDate AT TIME ZONE ''Central Standard Time'')';
    SET @dlp = N'CAST(0 AS BIT)';

    IF (@HasNew = 3)
        BEGIN
            SET @rd = N'COALESCE(D.ReportDate, ' + @rd + N')';
            SET @va = N'COALESCE(D.VintageAt, ' + @va + N')';
            SET @dlp = N'CAST(ISNULL(D.IsDLP, 0) AS BIT)';
        END

    -- The window applies to the gas day for actuals and to the issue day for forecasts; a
    -- forecast vintage's cells reach issue day + 3.
    SET @sql = N'
INSERT INTO #Mako (Src, ReportDate, VintageAt, IsDLP, GroupName, OperationName, CategoryDate, Value)
    SELECT x.Src, x.ReportDate, x.VintageAt, x.IsDLP, x.GroupName, x.OperationName, x.CategoryDate, x.Value
        FROM (
            SELECT CASE S.Name
                       WHEN ''PG&E Storage Activity Forecast'' THEN 6
                       WHEN ''PG&E Storage Activity Actual'' THEN 7
                       WHEN ''PG&E Supply & Demand Forecast'' THEN 8
                       ELSE 9
                   END AS Src,
                   ' + @rd + N' AS ReportDate,
                   ' + @va + N' AS VintageAt,
                   ' + @dlp + N' AS IsDLP,
                   G.Name AS GroupName, O.Name AS OperationName, D.CategoryDate, CAST(D.OperationValue AS FLOAT) AS Value
                FROM Mako.vendor.Operations_Forecast AS D
                    JOIN Mako.vendor.Operations_Forecast_Source AS S
                        ON S.Id = D.SourceId
                    JOIN Mako.vendor.Operations_Forecast_Group AS G
                        ON G.Id = D.GroupId
                    JOIN Mako.vendor.Operations_Forecast_Operation AS O
                        ON O.Id = D.OperationId
                    LEFT JOIN Mako.vendor.API_Info_Log AS L
                        ON L.Id = D.API_Log_Id
                WHERE S.Name IN (''PG&E Storage Activity Forecast'', ''PG&E Storage Activity Actual'',
                                 ''PG&E Supply & Demand Forecast'', ''PG&E Supply & Demand Actual'')
        ) AS x
        WHERE x.ReportDate BETWEEN @lo AND @hi;';

    EXEC sp_executesql @sql, N'@lo DATE, @hi DATE', @lo = @lo, @hi = @hi;

    -- =====================================================================================
    -- Pair Actual (sources 7, 9)
    -- =====================================================================================
    IF (@TablePair IS NULL OR @TablePair = N'Actual')
        BEGIN
            CREATE TABLE #AA
            (
                Src           TINYINT      NOT NULL,
                ReportDate    DATE         NOT NULL,
                GroupName     VARCHAR(150) COLLATE DATABASE_DEFAULT NOT NULL,
                OperationName VARCHAR(150) COLLATE DATABASE_DEFAULT NOT NULL,
                Value         FLOAT        NULL,
                Revised       BIT          NOT NULL
            );

            -- Placeholder cells arm holds (never sent to Mako), by Mako name.
            CREATE TABLE #AP
            (
                Src           TINYINT      NOT NULL,
                ReportDate    DATE         NOT NULL,
                GroupName     VARCHAR(150) COLLATE DATABASE_DEFAULT NOT NULL,
                OperationName VARCHAR(150) COLLATE DATABASE_DEFAULT NOT NULL
            );

            CREATE TABLE #DA
            (
                Src       TINYINT       NOT NULL,
                Issue     VARCHAR(16)   NOT NULL,
                KeyDate   DATE          NOT NULL,
                KeyValues NVARCHAR(512) COLLATE DATABASE_DEFAULT NOT NULL,
                ArmValue  FLOAT         NULL,
                MakoValue FLOAT         NULL,
                Class     VARCHAR(16)   NOT NULL
            );

            INSERT INTO #AA (Src, ReportDate, GroupName, OperationName, Value, Revised)
                SELECT CASE v.Endpoint WHEN 'storage' THEN 7 ELSE 9 END, v.ReportDate, v.GroupName, v.OperationName, v.OperationValue,
                       CASE WHEN a.ModifiedAtUtc > a.CreatedAtUtc THEN 1 ELSE 0 END
                    FROM arm.vw_Mako_Actual AS v
                        JOIN arm.PgeRow AS r
                            ON  r.Endpoint = v.Endpoint
                            AND r.MakoGroup = v.GroupName
                            AND r.MakoOperation = v.OperationName
                        JOIN arm.ActualValue AS a
                            ON  a.Endpoint = r.Endpoint
                            AND a.GasDay = v.ReportDate
                            AND a.RowOrdinal = r.RowOrdinal
                    WHERE v.ReportDate BETWEEN @lo AND @hi;

            INSERT INTO #AP (Src, ReportDate, GroupName, OperationName)
                SELECT CASE a.Endpoint WHEN 'storage' THEN 7 ELSE 9 END, a.GasDay, r.MakoGroup, r.MakoOperation
                    FROM arm.ActualValue AS a
                        JOIN arm.PgeRow AS r
                            ON  r.Endpoint = a.Endpoint
                            AND r.RowOrdinal = a.RowOrdinal
                    WHERE a.GasDay BETWEEN @lo AND @hi
                      AND a.IsPlaceholder = 1
                      AND a.IsDeleted = 0
                      AND r.MakoGroup IS NOT NULL;

            -- Mako rows of gas days arm holds, with no arm row.
            INSERT INTO #DA (Src, Issue, KeyDate, KeyValues, MakoValue, Class)
                SELECT m.Src, 'MISSING_IN_ARM', m.ReportDate,
                       CONCAT(m.Src, N'|', CONVERT(CHAR(10), m.ReportDate, 23), N'|', m.GroupName, N'|', m.OperationName),
                       m.Value,
                       CASE
                           WHEN m.IsDLP = 1 THEN 'DLP'
                           WHEN m.GroupName = 'Balancing Gas' AND m.OperationName = 'PG&E Total Gas in Storage' THEN 'TEMPLATE'
                           WHEN EXISTS (
                                    SELECT 1
                                        FROM #AP AS p
                                        WHERE p.Src = m.Src
                                          AND p.ReportDate = m.ReportDate
                                          AND p.GroupName = m.GroupName
                                          AND p.OperationName = m.OperationName
                                ) THEN CASE WHEN m.Value = 0 THEN 'PLACEHOLDER' ELSE 'UNEXPLAINED' END
                           ELSE 'UNEXPLAINED'
                       END
                    FROM #Mako AS m
                    WHERE m.Src IN (7, 9)
                      AND EXISTS (
                            SELECT 1
                                FROM arm.ActualValue AS d
                                WHERE d.Endpoint = CASE m.Src WHEN 7 THEN 'storage' ELSE 'supplydemand' END
                                  AND d.GasDay = m.ReportDate
                          )
                      AND NOT EXISTS (
                            SELECT 1
                                FROM #AA AS a
                                WHERE a.Src = m.Src
                                  AND a.ReportDate = m.ReportDate
                                  AND a.GroupName = m.GroupName
                                  AND a.OperationName = m.OperationName
                          );

            -- arm rows of gas days Mako holds, with no Mako row.
            INSERT INTO #DA (Src, Issue, KeyDate, KeyValues, ArmValue, Class)
                SELECT a.Src, 'MISSING_IN_MAKO', a.ReportDate,
                       CONCAT(a.Src, N'|', CONVERT(CHAR(10), a.ReportDate, 23), N'|', a.GroupName, N'|', a.OperationName),
                       a.Value,
                       CASE
                           WHEN a.Src = 7 AND a.GroupName = 'Inventory' AND a.ReportDate < '2026-09-14' THEN 'TEMPLATE'
                           ELSE 'UNEXPLAINED'
                       END
                    FROM #AA AS a
                    WHERE EXISTS (
                            SELECT 1
                                FROM #Mako AS d
                                WHERE d.Src = a.Src
                                  AND d.ReportDate = a.ReportDate
                          )
                      AND NOT EXISTS (
                            SELECT 1
                                FROM #Mako AS m
                                WHERE m.Src = a.Src
                                  AND m.ReportDate = a.ReportDate
                                  AND m.GroupName = a.GroupName
                                  AND m.OperationName = a.OperationName
                          );

            INSERT INTO #DA (Src, Issue, KeyDate, KeyValues, ArmValue, MakoValue, Class)
                SELECT a.Src, 'VALUE_DIFF', a.ReportDate,
                       CONCAT(a.Src, N'|', CONVERT(CHAR(10), a.ReportDate, 23), N'|', a.GroupName, N'|', a.OperationName),
                       a.Value, m.Value,
                       CASE
                           WHEN m.IsDLP = 1 THEN 'DLP'
                           WHEN m.Value = 0 THEN 'LEGACY_ZERO'
                           WHEN a.Revised = 1 THEN 'REVISED'
                           ELSE 'UNEXPLAINED'
                       END
                    FROM #AA AS a
                        JOIN #Mako AS m
                            ON  m.Src = a.Src
                            AND m.ReportDate = a.ReportDate
                            AND m.GroupName = a.GroupName
                            AND m.OperationName = a.OperationName
                    WHERE ABS(a.Value - m.Value) > 1E-6 * ABS(a.Value)
                       OR (a.Value = 0 AND m.Value <> 0);

            SELECT @n = COUNT_BIG(*)
                FROM #AA;

            INSERT INTO #Result (TablePair, Issue, KeyValues, ColumnName, ArmValue, MakoValue)
                SELECT N'Actual', 'SUMMARY',
                       CONCAT(N'gas day ', CONVERT(CHAR(10), @lo, 23), N'..', CONVERT(CHAR(10), @hi, 23)),
                       N'Mako.vendor.Operations_Forecast sources 7, 9',
                       CONCAT(@n, N' arm row(s)'),
                       CONCAT(ISNULL(SUM(CASE WHEN d.Issue = 'MISSING_IN_MAKO' THEN 1 ELSE 0 END), 0), N' MISSING_IN_MAKO, ',
                              ISNULL(SUM(CASE WHEN d.Issue = 'MISSING_IN_ARM' THEN 1 ELSE 0 END), 0), N' MISSING_IN_ARM, ',
                              ISNULL(SUM(CASE WHEN d.Issue = 'VALUE_DIFF' THEN 1 ELSE 0 END), 0), N' VALUE_DIFF')
                    FROM #DA AS d;

            -- G-A1: S&D actuals equal except a legacy all-zero vintage (LEGACY_ZERO once arm holds
            -- the real values, PLACEHOLDER while arm still flags the column unpublished).
            SELECT @Fail = COUNT_BIG(*)
                FROM #DA
                WHERE Src = 9
                  AND Class NOT IN ('LEGACY_ZERO', 'PLACEHOLDER');

            -- G-A2: storage equal except placeholders, legacy zeros, the template row and arm revisions.
            SELECT @Info = COUNT_BIG(*)
                FROM #DA
                WHERE Src = 7
                  AND Class NOT IN ('PLACEHOLDER', 'LEGACY_ZERO', 'TEMPLATE', 'REVISED');

            INSERT INTO #Result (TablePair, Issue, KeyValues, ColumnName, ArmValue, MakoValue)
                VALUES (N'Actual', 'GATE', N'G-A1 S&D actuals: every legacy cell equal (except a legacy all-zero vintage: LEGACY_ZERO / PLACEHOLDER)',
                        CASE WHEN @Fail = 0 THEN N'PASS' ELSE N'FAIL' END, CONCAT(@Fail, N' cell(s)'), N'0'),
                       (N'Actual', 'GATE', N'G-A2 storage actuals: equal except PLACEHOLDER / LEGACY_ZERO / TEMPLATE / REVISED',
                        CASE WHEN @Info = 0 THEN N'PASS' ELSE N'FAIL' END, CONCAT(@Info, N' cell(s)'), N'0');

            SELECT @Fail = COUNT_BIG(*)
                FROM #DA
                WHERE Issue IN ('MISSING_IN_ARM', 'MISSING_IN_MAKO')
                  AND KeyDate >= '2026-09-14'
                  AND Class <> 'PLACEHOLDER';

            INSERT INTO #Result (TablePair, Issue, KeyValues, ColumnName, ArmValue, MakoValue)
                VALUES (N'Actual', 'GATE', N'G-K actual key sets from 2026-09-14 equal (except MISSING_IN_ARM PLACEHOLDER)',
                        CASE WHEN @Fail = 0 THEN N'PASS' ELSE N'FAIL' END, CONCAT(@Fail, N' key(s)'), N'0');

            INSERT INTO #Result (TablePair, Issue, KeyValues, ColumnName, ArmValue, MakoValue, DayBlock)
                SELECT N'Actual', 'LEGACY_ZERO_DAY', CONCAT(z.Src, N'|', CONVERT(NVARCHAR(10), z.KeyDate, 23)), NULL, CONCAT(z.Cells, N' cell(s)'), NULL, 'LEGACY_ZERO'
                    FROM (
                        SELECT d.Src, d.KeyDate, COUNT(*) AS Cells
                            FROM #DA AS d
                            WHERE d.Class = 'LEGACY_ZERO'
                            GROUP BY d.Src, d.KeyDate
                    ) AS z;

            INSERT INTO #Result (TablePair, Issue, KeyValues, ColumnName, ArmValue, MakoValue, DayBlock)
                SELECT x.Pair, x.Issue, x.KeyValues, NULL, x.ArmValue, x.MakoValue, x.Class
                    FROM (
                        SELECT N'Actual' AS Pair, d.Issue, d.KeyValues,
                               CONVERT(NVARCHAR(256), d.ArmValue, 3) AS ArmValue,
                               CONVERT(NVARCHAR(256), d.MakoValue, 3) AS MakoValue,
                               d.Class,
                               ROW_NUMBER() OVER (PARTITION BY d.Issue ORDER BY d.KeyDate, d.KeyValues) AS rn
                            FROM #DA AS d
                    ) AS x
                    WHERE x.rn <= @MaxRowsPerIssue;
        END

    -- =====================================================================================
    -- Pair Forecast (sources 6, 8)
    -- =====================================================================================
    IF (@TablePair IS NULL OR @TablePair = N'Forecast')
        BEGIN
            -- arm's latest versions as the merge writes them (no placeholders).
            CREATE TABLE #AF
            (
                Src           TINYINT      NOT NULL,
                ReportDate    DATE         NOT NULL,
                GroupName     VARCHAR(150) COLLATE DATABASE_DEFAULT NOT NULL,
                OperationName VARCHAR(150) COLLATE DATABASE_DEFAULT NOT NULL,
                CategoryDate  DATE         NOT NULL,
                Value         FLOAT        NULL
            );

            -- Every arm version's STORED values, placeholders included (G-F1).
            CREATE TABLE #FV
            (
                Src           TINYINT      NOT NULL,
                IssueDate     DATE         NOT NULL,
                VersionSeq    SMALLINT     NOT NULL,
                IsLatest      BIT          NOT NULL,
                GroupName     VARCHAR(150) COLLATE DATABASE_DEFAULT NOT NULL,
                OperationName VARCHAR(150) COLLATE DATABASE_DEFAULT NOT NULL,
                GasDay        DATE         NOT NULL,
                Value         FLOAT        NULL,
                IsPlaceholder BIT          NOT NULL
            );

            CREATE TABLE #LV
            (
                VKey       INT               NOT NULL PRIMARY KEY,
                Src        TINYINT           NOT NULL,
                IssueDate  DATE              NOT NULL,
                VintageAt  DATETIMEOFFSET(0) NULL,
                Days       INT               NOT NULL,
                Cells      INT               NOT NULL,
                Matched    BIT               NOT NULL DEFAULT (0),
                Class      VARCHAR(16)       NULL
            );

            CREATE TABLE #DF
            (
                Issue     VARCHAR(16)   NOT NULL,
                KeyDate   DATE          NOT NULL,
                KeyValues NVARCHAR(512) COLLATE DATABASE_DEFAULT NOT NULL,
                ArmValue  FLOAT         NULL,
                MakoValue FLOAT         NULL,
                Class     VARCHAR(16)   NOT NULL
            );

            INSERT INTO #AF (Src, ReportDate, GroupName, OperationName, CategoryDate, Value)
                SELECT CASE v.Endpoint WHEN 'storage' THEN 6 ELSE 8 END, v.ReportDate, v.GroupName, v.OperationName, v.CategoryDate, v.OperationValue
                    FROM arm.vw_Mako_Forecast AS v
                    WHERE v.ReportDate BETWEEN DATEADD(DAY, -1, @lo) AND @hi;

            INSERT INTO #FV (Src, IssueDate, VersionSeq, IsLatest, GroupName, OperationName, GasDay, Value, IsPlaceholder)
                SELECT CASE f.Endpoint WHEN 'storage' THEN 6 ELSE 8 END, f.IssueDate, f.VersionSeq,
                       CASE
                           WHEN f.VersionSeq = (
                                    SELECT MAX(l.VersionSeq)
                                        FROM arm.ForecastVersion AS l
                                        WHERE l.Endpoint = f.Endpoint
                                          AND l.IssueDate = f.IssueDate
                                ) THEN 1
                           ELSE 0
                       END,
                       r.MakoGroup, r.MakoOperation, f.GasDay, CAST(f.Value AS FLOAT), f.IsPlaceholder
                    FROM arm.ForecastValue AS f
                        JOIN arm.PgeRow AS r
                            ON  r.Endpoint = f.Endpoint
                            AND r.RowOrdinal = f.RowOrdinal
                    WHERE f.IssueDate BETWEEN DATEADD(DAY, -1, @lo) AND @hi
                      AND f.Value IS NOT NULL
                      AND r.MakoGroup IS NOT NULL;

            -- ---- G-F1: legacy vintages (one per issue day) against arm's stored versions ------
            INSERT INTO #LV (VKey, Src, IssueDate, VintageAt, Days, Cells)
                SELECT DENSE_RANK() OVER (ORDER BY m.Src, m.ReportDate, m.VintageAt), m.Src, m.ReportDate, m.VintageAt,
                       COUNT(DISTINCT m.CategoryDate), COUNT(*)
                    FROM #Mako AS m
                    WHERE m.Src IN (6, 8)
                      AND m.IsDLP = 0
                    GROUP BY m.Src, m.ReportDate, m.VintageAt;

            -- Four days: equal, on all cells, to SOME version of the same issue day.
            UPDATE v
                SET v.Matched = 1
                FROM #LV AS v
                WHERE v.Days = 4
                  AND EXISTS (
                        SELECT 1
                            FROM #Mako AS m
                                JOIN #FV AS a
                                    ON  a.Src = m.Src
                                    AND a.IssueDate = v.IssueDate
                                    AND a.GroupName = m.GroupName
                                    AND a.OperationName = m.OperationName
                                    AND a.GasDay = m.CategoryDate
                                    AND (a.Value = m.Value OR ABS(a.Value - m.Value) <= 1E-6 * ABS(a.Value))
                            WHERE m.Src = v.Src
                              AND m.ReportDate = v.IssueDate
                              AND m.IsDLP = 0
                              AND ISNULL(m.VintageAt, '0001-01-01') = ISNULL(v.VintageAt, '0001-01-01')
                            GROUP BY a.VersionSeq
                            HAVING COUNT(*) = v.Cells
                      );

            -- Three days (yesterday's plan): equal, on the shared days, to the LAST version of the
            -- previous issue day.
            UPDATE v
                SET v.Matched = 1
                FROM #LV AS v
                WHERE v.Days < 4
                  AND (
                        SELECT COUNT(*)
                            FROM #Mako AS m
                                JOIN #FV AS a
                                    ON  a.Src = m.Src
                                    AND a.IssueDate = DATEADD(DAY, -1, v.IssueDate)
                                    AND a.IsLatest = 1
                                    AND a.GroupName = m.GroupName
                                    AND a.OperationName = m.OperationName
                                    AND a.GasDay = m.CategoryDate
                                    AND (a.Value = m.Value OR ABS(a.Value - m.Value) <= 1E-6 * ABS(a.Value))
                            WHERE m.Src = v.Src
                              AND m.ReportDate = v.IssueDate
                              AND m.IsDLP = 0
                              AND ISNULL(m.VintageAt, '0001-01-01') = ISNULL(v.VintageAt, '0001-01-01')
                      ) = v.Cells;

            UPDATE v
                SET v.Class = CASE
                                  WHEN v.Matched = 1 THEN 'MATCHED'
                                  WHEN @FirstFc IS NULL OR v.VintageAt < @FirstFc THEN 'BEFORE_ARM'
                                  WHEN NOT EXISTS (
                                           SELECT 1
                                               FROM #FV AS a
                                               WHERE a.Src = v.Src
                                                 AND a.IssueDate = CASE WHEN v.Days = 4 THEN v.IssueDate ELSE DATEADD(DAY, -1, v.IssueDate) END
                                       ) THEN 'BEFORE_ARM'
                                  ELSE 'CAPTURE_MISS'
                              END
                FROM #LV AS v;

            -- ---- key compare: arm's latest version vs Mako, issue days both hold ---------------
            INSERT INTO #DF (Issue, KeyDate, KeyValues, MakoValue, Class)
                SELECT 'MISSING_IN_ARM', m.ReportDate,
                       CONCAT(m.Src, N'|', CONVERT(CHAR(10), m.ReportDate, 23), N'|', m.GroupName, N'|', m.OperationName, N'|', CONVERT(CHAR(10), m.CategoryDate, 23)),
                       m.Value,
                       CASE
                           WHEN m.IsDLP = 1 THEN 'DLP'
                           WHEN m.Value = 0
                                AND EXISTS (
                                        SELECT 1
                                            FROM arm.PgeRow AS r
                                            WHERE r.Endpoint = 'storage'
                                              AND m.Src = 6
                                              AND r.ForecastZeroIsPlaceholder = 1
                                              AND r.MakoGroup = m.GroupName
                                              AND r.MakoOperation = m.OperationName
                                    ) THEN 'PLACEHOLDER'
                           WHEN m.GroupName = 'Balancing Gas' AND m.OperationName = 'PG&E Total Gas in Storage' THEN 'TEMPLATE'
                           ELSE 'UNEXPLAINED'
                       END
                    FROM #Mako AS m
                    WHERE m.Src IN (6, 8)
                      AND EXISTS (
                            SELECT 1
                                FROM #AF AS d
                                WHERE d.Src = m.Src
                                  AND d.ReportDate = m.ReportDate
                          )
                      AND NOT EXISTS (
                            SELECT 1
                                FROM #AF AS a
                                WHERE a.Src = m.Src
                                  AND a.ReportDate = m.ReportDate
                                  AND a.GroupName = m.GroupName
                                  AND a.OperationName = m.OperationName
                                  AND a.CategoryDate = m.CategoryDate
                          );

            INSERT INTO #DF (Issue, KeyDate, KeyValues, ArmValue, Class)
                SELECT 'MISSING_IN_MAKO', a.ReportDate,
                       CONCAT(a.Src, N'|', CONVERT(CHAR(10), a.ReportDate, 23), N'|', a.GroupName, N'|', a.OperationName, N'|', CONVERT(CHAR(10), a.CategoryDate, 23)),
                       a.Value, 'UNEXPLAINED'
                    FROM #AF AS a
                    WHERE a.ReportDate BETWEEN @lo AND @hi
                      AND EXISTS (
                            SELECT 1
                                FROM #Mako AS d
                                WHERE d.Src = a.Src
                                  AND d.ReportDate = a.ReportDate
                          )
                      AND NOT EXISTS (
                            SELECT 1
                                FROM #Mako AS m
                                WHERE m.Src = a.Src
                                  AND m.ReportDate = a.ReportDate
                                  AND m.GroupName = a.GroupName
                                  AND m.OperationName = a.OperationName
                                  AND m.CategoryDate = a.CategoryDate
                          );

            INSERT INTO #DF (Issue, KeyDate, KeyValues, ArmValue, MakoValue, Class)
                SELECT 'VALUE_DIFF', a.ReportDate,
                       CONCAT(a.Src, N'|', CONVERT(CHAR(10), a.ReportDate, 23), N'|', a.GroupName, N'|', a.OperationName, N'|', CONVERT(CHAR(10), a.CategoryDate, 23)),
                       a.Value, m.Value,
                       CASE WHEN m.IsDLP = 1 THEN 'DLP' ELSE 'LATER_PLAN' END
                    FROM #AF AS a
                        JOIN #Mako AS m
                            ON  m.Src = a.Src
                            AND m.ReportDate = a.ReportDate
                            AND m.GroupName = a.GroupName
                            AND m.OperationName = a.OperationName
                            AND m.CategoryDate = a.CategoryDate
                    WHERE a.ReportDate BETWEEN @lo AND @hi
                      AND (ABS(a.Value - m.Value) > 1E-6 * ABS(a.Value) OR (a.Value = 0 AND m.Value <> 0));

            SELECT @n = COUNT_BIG(*)
                FROM #AF
                WHERE ReportDate BETWEEN @lo AND @hi;

            INSERT INTO #Result (TablePair, Issue, KeyValues, ColumnName, ArmValue, MakoValue)
                SELECT N'Forecast', 'SUMMARY',
                       CONCAT(N'issue day ', CONVERT(CHAR(10), @lo, 23), N'..', CONVERT(CHAR(10), @hi, 23)),
                       N'Mako.vendor.Operations_Forecast sources 6, 8',
                       CONCAT(@n, N' arm row(s) (latest versions)'),
                       CONCAT(ISNULL(SUM(CASE WHEN d.Issue = 'MISSING_IN_MAKO' THEN 1 ELSE 0 END), 0), N' MISSING_IN_MAKO, ',
                              ISNULL(SUM(CASE WHEN d.Issue = 'MISSING_IN_ARM' THEN 1 ELSE 0 END), 0), N' MISSING_IN_ARM, ',
                              ISNULL(SUM(CASE WHEN d.Issue = 'VALUE_DIFF' THEN 1 ELSE 0 END), 0), N' VALUE_DIFF')
                    FROM #DF AS d;

            SELECT @Fail = COUNT_BIG(*)
                FROM #LV
                WHERE Class = 'CAPTURE_MISS';

            SELECT @Info = COUNT_BIG(*)
                FROM #LV
                WHERE Class = 'BEFORE_ARM';

            INSERT INTO #Result (TablePair, Issue, KeyValues, ColumnName, ArmValue, MakoValue)
                VALUES (N'Forecast', 'GATE', N'G-F1 every legacy forecast vintage equals (stored values, placeholders included) some arm version of its issue day; 3-day vintages the previous issue day''s last version',
                        CASE WHEN @Fail = 0 THEN N'PASS' ELSE N'FAIL' END, CONCAT(@Fail, N' CAPTURE_MISS vintage(s)'), N'0'),
                       (N'Forecast', 'GATE', N'G-F1 legacy vintages issued before arm''s first forecast version (not compared)',
                        N'INFO', CONCAT(@Info, N' vintage(s)'), NULL);

            SELECT @Fail = COUNT_BIG(*)
                FROM #DF
                WHERE Issue IN ('MISSING_IN_ARM', 'MISSING_IN_MAKO')
                  AND KeyDate >= '2026-09-14'
                  AND Class NOT IN ('PLACEHOLDER');

            SELECT @Info = COUNT_BIG(*)
                FROM #DF
                WHERE Class = 'DLP';

            INSERT INTO #Result (TablePair, Issue, KeyValues, ColumnName, ArmValue, MakoValue)
                VALUES (N'Forecast', 'GATE', N'G-K forecast key sets from 2026-09-14 equal (except MISSING_IN_ARM PLACEHOLDER)',
                        CASE WHEN @Fail = 0 THEN N'PASS' ELSE N'FAIL' END, CONCAT(@Fail, N' key(s)'), N'0'),
                       (N'Forecast', 'GATE', N'Merge-written (IsDLP = 1) rows that differ from arm (expected 0 after the switch)',
                        CASE WHEN @Info = 0 THEN N'PASS' ELSE N'FAIL' END, CONCAT(@Info, N' difference(s)'), N'0');

            INSERT INTO #Result (TablePair, Issue, KeyValues, ColumnName, ArmValue, MakoValue, DayBlock)
                SELECT TOP (@MaxRowsPerIssue) N'Forecast', 'VINTAGE_MISS',
                       CONCAT(N'legacy vintage ', v.Src, N'|', CONVERT(CHAR(10), v.IssueDate, 23), N' (', v.Days, N' day(s)) fetched ',
                              CONVERT(NVARCHAR(30), v.VintageAt, 126)),
                       NULL, NULL, CONCAT(v.Cells, N' cell(s)'), v.Class
                    FROM #LV AS v
                    WHERE v.Matched = 0
                    ORDER BY v.IssueDate, v.Src;

            INSERT INTO #Result (TablePair, Issue, KeyValues, ColumnName, ArmValue, MakoValue, DayBlock)
                SELECT x.Pair, x.Issue, x.KeyValues, NULL, x.ArmValue, x.MakoValue, x.Class
                    FROM (
                        SELECT N'Forecast' AS Pair, d.Issue, d.KeyValues,
                               CONVERT(NVARCHAR(256), d.ArmValue, 3) AS ArmValue,
                               CONVERT(NVARCHAR(256), d.MakoValue, 3) AS MakoValue,
                               d.Class,
                               ROW_NUMBER() OVER (PARTITION BY d.Issue ORDER BY d.KeyDate, d.KeyValues) AS rn
                            FROM #DF AS d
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
                     WHEN 'LEGACY_ZERO_DAY' THEN 3
                     ELSE 4
                 END,
                 r.Issue,
                 r.Seq;
END
GO
