USE [Eurostat];
GO

-- =====================================================================================
-- Eurostat 004 - arm.usp_CompareArmToMako (design P9, §10 steps 5 and 9)
--
-- WHERE IT RUNS    ARMH-OPSDB01 / database Eurostat. The proc READS Mako; it never writes it.
--                  Every Mako reference is dynamic SQL, so creating the proc does not depend
--                  on Mako's shape (it works before and after H1/H2).
-- WHAT IT CHANGES  CREATE OR ALTER of arm.usp_CompareArmToMako. Nothing else.
-- ORDER (§10)      Step 2, after 003. Used daily in the shadow (step 5, LABEL mode) and after
--                  the switch (step 9, CODE mode). Dropped later (step 11).
-- RE-RUNNABLE      Yes. REVERT: DROP PROCEDURE arm.usp_CompareArmToMako.
--
-- Output: one result set in the shape of arm.usp_CompareArmToDbo -
--   (TablePair, Issue, KeyValues, ColumnName, ArmValue, MakoValue), Issue one of
--   MISSING_IN_MAKO   a live arm key absent from Mako (within the window). In LABEL mode
--                     status-only arm rows are not listed (the legacy never stored them);
--                     SUMMARY counts them
--   MISSING_IN_ARM    a Mako key with no live arm row (within the window)
--   VALUE_DIFF        one row per differing column of a key-matched pair: Value always; in
--                     CODE mode also ObsFlag, ConfStatus and every label column
--   UNRESOLVED_LABEL  LABEL mode only: a label stored in Mako that no arm.DimensionCode row
--                     of the dataset holds (current or not), with its Mako row count. This
--                     is the list the owner approves for H1 (§9.5 H1 step 4)
--   SUMMARY           per dataset: mode, window, row counts and the exact issue counts
--                     (the listed rows are capped at @MaxRowsPerIssue per issue).
-- Keys:
--   LABEL mode  (TimeYear, TimeMonth, the label of every dimension). arm labels are the
--               CURRENT LabelEn of arm.DimensionCode. Mako is reduced to its newest copy
--               per key (highest API_Log_Id, then Id) - nrg_chdd_m holds up to 519 (D1).
--   CODE mode   (TimeYear, TimeMonth, every code column). Auto-selected per table once the
--               Mako table has UX_<table>_NaturalKey (H1 / H2).
-- Values: arm ObsValue is CAST to FLOAT exactly as Mako.DLP.merge_eurostat writes it, and
-- compared typed and NULL-safe; text shows FLOAT style 3 (17 digits, lossless).
--
-- Parameters
--   @DatasetCode     nrg_cb_gasm | nrg_ti_gasm | nrg_te_gasm | nrg_cb_pem | nrg_chdd_m; NULL = all
--   @Mode            Label | Code; NULL = auto per table (see above)
--   @PeriodFrom/To   first-of-month window; NULL = arm's own live MIN / MAX Period.
--                    ⚠ For ti/te the full window is ~2.6M rows per side in tempdb; in the
--                    shadow pass a recent window, e.g.
--                    EXEC arm.usp_CompareArmToMako @DatasetCode = 'nrg_ti_gasm', @PeriodFrom = '2024-01-01';
--                    For H1's approved list run every table with the full window once.
--   @MaxRowsPerIssue rows listed per issue type and dataset (default 1000)
-- Expected shadow results are listed in design §10 step 5.
-- =====================================================================================

CREATE OR ALTER PROCEDURE arm.usp_CompareArmToMako
    @DatasetCode     VARCHAR(20) = NULL,
    @Mode            VARCHAR(5)  = NULL,
    @PeriodFrom      DATE        = NULL,
    @PeriodTo        DATE        = NULL,
    @MaxRowsPerIssue INT         = 1000
AS
BEGIN
    SET NOCOUNT ON;

    DECLARE @sql        NVARCHAR(MAX),
            @Ord        INT,
            @Ds         VARCHAR(20),
            @MakoTable  NVARCHAR(200),
            @IxName     SYSNAME,
            @CurMode    VARCHAR(5),
            @Flag       INT,
            @lo         DATE,
            @hi         DATE,
            @mn         DATE,
            @mx         DATE,
            @yLo        INT,
            @yHi        INT,
            @loYm       INT,
            @hiYm       INT,
            @i          INT,
            @ArmCol     SYSNAME,
            @DimId      VARCHAR(20),
            @MakoLabel  SYSNAME,
            @MakoCode   SYSNAME,
            @KExpr      NVARCHAR(400),
            @ArmK       NVARCHAR(MAX),
            @ArmL       NVARCHAR(MAX),
            @ArmJoins   NVARCHAR(MAX),
            @MakoK      NVARCHAR(MAX),
            @MakoL      NVARCHAR(MAX),
            @MakoPart   NVARCHAR(MAX),
            @MakoFlags  NVARCHAR(400),
            @Unpivot    NVARCHAR(MAX),
            @C1         SYSNAME,
            @C2         SYSNAME,
            @C3         SYSNAME,
            @C4         SYSNAME,
            @C5         SYSNAME,
            @ArmRows    BIGINT,
            @ArmValued  BIGINT,
            @MakoRows   BIGINT,
            @MakoKeys   BIGINT,
            @MissMako   BIGINT,
            @MissArm    BIGINT,
            @Diffs      BIGINT;

    IF (@DatasetCode IS NOT NULL
        AND @DatasetCode NOT IN ('nrg_cb_gasm', 'nrg_ti_gasm', 'nrg_te_gasm', 'nrg_cb_pem', 'nrg_chdd_m'))
        BEGIN
            THROW 51610, N'arm.usp_CompareArmToMako: @DatasetCode must be nrg_cb_gasm, nrg_ti_gasm, nrg_te_gasm, nrg_cb_pem, nrg_chdd_m or NULL.', 1;
        END

    IF (@Mode IS NOT NULL AND @Mode NOT IN ('Label', 'Code'))
        BEGIN
            THROW 51610, N'arm.usp_CompareArmToMako: @Mode must be Label, Code or NULL (auto).', 1;
        END

    IF (@PeriodFrom IS NOT NULL AND @PeriodTo IS NOT NULL AND @PeriodFrom > @PeriodTo)
        BEGIN
            THROW 51610, N'arm.usp_CompareArmToMako: @PeriodFrom must not be after @PeriodTo.', 1;
        END

    IF (@MaxRowsPerIssue IS NULL OR @MaxRowsPerIssue < 1)
        BEGIN
            SET @MaxRowsPerIssue = 1000;
        END

    -- ---- the column map (design §9.1): arm column, JSON-stat dimension, Mako label / code ------
    DECLARE @Dims TABLE
    (
        DatasetCode VARCHAR(20) NOT NULL,
        Ord         INT         NOT NULL,
        ArmCol      SYSNAME     NOT NULL,
        DimensionId VARCHAR(20) NOT NULL,
        MakoLabel   SYSNAME     NOT NULL,
        MakoCode    SYSNAME     NOT NULL,
        PRIMARY KEY (DatasetCode, Ord)
    );

    INSERT INTO @Dims (DatasetCode, Ord, ArmCol, DimensionId, MakoLabel, MakoCode)
        VALUES ('nrg_cb_gasm', 1, N'Freq',     'freq',      N'TimeFrequency',      N'FreqCode'),
               ('nrg_cb_gasm', 2, N'NrgBal',   'nrg_bal',   N'EnergyBalance',      N'NrgBalCode'),
               ('nrg_cb_gasm', 3, N'Siec',     'siec',      N'SIEC',               N'SiecCode'),
               ('nrg_cb_gasm', 4, N'Unit',     'unit',      N'UnitOfMeasure',      N'UnitCode'),
               ('nrg_cb_gasm', 5, N'Geo',      'geo',       N'GeopiliticalEntity', N'GeoCode'),
               ('nrg_ti_gasm', 1, N'Freq',     'freq',      N'TimeFrequency',      N'FreqCode'),
               ('nrg_ti_gasm', 2, N'Siec',     'siec',      N'SIEC',               N'SiecCode'),
               ('nrg_ti_gasm', 3, N'Partner',  'partner',   N'Partner',            N'PartnerCode'),
               ('nrg_ti_gasm', 4, N'Unit',     'unit',      N'UnitOfMeasure',      N'UnitCode'),
               ('nrg_ti_gasm', 5, N'Geo',      'geo',       N'GeopiliticalEntity', N'GeoCode'),
               ('nrg_te_gasm', 1, N'Freq',     'freq',      N'TimeFrequency',      N'FreqCode'),
               ('nrg_te_gasm', 2, N'Siec',     'siec',      N'SIEC',               N'SiecCode'),
               ('nrg_te_gasm', 3, N'Partner',  'partner',   N'Partner',            N'PartnerCode'),
               ('nrg_te_gasm', 4, N'Unit',     'unit',      N'UnitOfMeasure',      N'UnitCode'),
               ('nrg_te_gasm', 5, N'Geo',      'geo',       N'GeopiliticalEntity', N'GeoCode'),
               ('nrg_cb_pem',  1, N'Freq',     'freq',      N'TimeFrequency',      N'FreqCode'),
               ('nrg_cb_pem',  2, N'Siec',     'siec',      N'SIEC',               N'SiecCode'),
               ('nrg_cb_pem',  3, N'Unit',     'unit',      N'UnitOfMeasure',      N'UnitCode'),
               ('nrg_cb_pem',  4, N'Geo',      'geo',       N'GeopiliticalEntity', N'GeoCode'),
               ('nrg_chdd_m',  1, N'Freq',     'freq',      N'TimeFrequency',      N'FreqCode'),
               ('nrg_chdd_m',  2, N'Unit',     'unit',      N'UnitOfMeasure',      N'UnitCode'),
               ('nrg_chdd_m',  3, N'IndicNrg', 'indic_nrg', N'EnergyIndicator',    N'IndicNrgCode'),
               ('nrg_chdd_m',  4, N'Geo',      'geo',       N'GeopiliticalEntity', N'GeoCode');

    DECLARE @Datasets TABLE (Ord INT NOT NULL PRIMARY KEY, DatasetCode VARCHAR(20) NOT NULL);

    INSERT INTO @Datasets (Ord, DatasetCode)
        VALUES (1, 'nrg_chdd_m'), (2, 'nrg_cb_gasm'), (3, 'nrg_cb_pem'), (4, 'nrg_ti_gasm'), (5, 'nrg_te_gasm');

    IF (@DatasetCode IS NOT NULL)
        BEGIN
            DELETE FROM @Datasets
                WHERE DatasetCode <> @DatasetCode;
        END

    -- ---- work tables (one dataset at a time; K = the comparison key in the chosen mode) -------
    CREATE TABLE #A
    (
        Y          INT           NOT NULL,
        M          INT           NOT NULL,
        K1         NVARCHAR(150) COLLATE DATABASE_DEFAULT NOT NULL,
        K2         NVARCHAR(150) COLLATE DATABASE_DEFAULT NOT NULL,
        K3         NVARCHAR(150) COLLATE DATABASE_DEFAULT NOT NULL,
        K4         NVARCHAR(150) COLLATE DATABASE_DEFAULT NOT NULL,
        K5         NVARCHAR(150) COLLATE DATABASE_DEFAULT NOT NULL,
        L1         NVARCHAR(150) COLLATE DATABASE_DEFAULT NULL,
        L2         NVARCHAR(150) COLLATE DATABASE_DEFAULT NULL,
        L3         NVARCHAR(150) COLLATE DATABASE_DEFAULT NULL,
        L4         NVARCHAR(150) COLLATE DATABASE_DEFAULT NULL,
        L5         NVARCHAR(150) COLLATE DATABASE_DEFAULT NULL,
        Value      FLOAT         NULL,
        ObsFlag    VARCHAR(10)   COLLATE DATABASE_DEFAULT NULL,
        ConfStatus VARCHAR(4)    COLLATE DATABASE_DEFAULT NULL
    );

    CREATE TABLE #M
    (
        Y          INT           NOT NULL,
        M          INT           NOT NULL,
        K1         NVARCHAR(150) COLLATE DATABASE_DEFAULT NOT NULL,
        K2         NVARCHAR(150) COLLATE DATABASE_DEFAULT NOT NULL,
        K3         NVARCHAR(150) COLLATE DATABASE_DEFAULT NOT NULL,
        K4         NVARCHAR(150) COLLATE DATABASE_DEFAULT NOT NULL,
        K5         NVARCHAR(150) COLLATE DATABASE_DEFAULT NOT NULL,
        L1         NVARCHAR(150) COLLATE DATABASE_DEFAULT NULL,
        L2         NVARCHAR(150) COLLATE DATABASE_DEFAULT NULL,
        L3         NVARCHAR(150) COLLATE DATABASE_DEFAULT NULL,
        L4         NVARCHAR(150) COLLATE DATABASE_DEFAULT NULL,
        L5         NVARCHAR(150) COLLATE DATABASE_DEFAULT NULL,
        Value      FLOAT         NULL,
        ObsFlag    VARCHAR(10)   COLLATE DATABASE_DEFAULT NULL,
        ConfStatus VARCHAR(4)    COLLATE DATABASE_DEFAULT NULL
    );

    CREATE TABLE #D
    (
        Seq        INT           IDENTITY(1, 1) NOT NULL PRIMARY KEY,
        KeyValues  NVARCHAR(512) COLLATE DATABASE_DEFAULT NULL,
        ColumnName NVARCHAR(128) COLLATE DATABASE_DEFAULT NULL,
        ArmValue   NVARCHAR(256) COLLATE DATABASE_DEFAULT NULL,
        MakoValue  NVARCHAR(256) COLLATE DATABASE_DEFAULT NULL
    );

    CREATE TABLE #Result
    (
        Seq        INT           IDENTITY(1, 1) NOT NULL,
        TablePair  NVARCHAR(128) COLLATE DATABASE_DEFAULT NOT NULL,
        Issue      VARCHAR(16)   NOT NULL,
        KeyValues  NVARCHAR(512) COLLATE DATABASE_DEFAULT NULL,
        ColumnName NVARCHAR(128) COLLATE DATABASE_DEFAULT NULL,
        ArmValue   NVARCHAR(400) COLLATE DATABASE_DEFAULT NULL,
        MakoValue  NVARCHAR(400) COLLATE DATABASE_DEFAULT NULL
    );

    DECLARE ds_cur CURSOR LOCAL FAST_FORWARD FOR
        SELECT d.Ord, d.DatasetCode
            FROM @Datasets AS d
            ORDER BY d.Ord;

    OPEN ds_cur;

    FETCH NEXT FROM ds_cur
        INTO @Ord, @Ds;

    WHILE (@@FETCH_STATUS = 0)
        BEGIN
            TRUNCATE TABLE #A;
            TRUNCATE TABLE #M;
            TRUNCATE TABLE #D;

            SET @MakoTable = N'Mako.ESTAT.' + QUOTENAME(@Ds);
            SET @IxName = N'UX_' + @Ds + N'_NaturalKey';

            -- ---- mode ---------------------------------------------------------------------
            -- (EXEC parameter values must be variables or literals, never expressions.)
            SET @Flag = 0;

            EXEC sp_executesql
                N'SELECT @x = COUNT(*)
                      FROM Mako.sys.indexes AS i
                      WHERE i.object_id = OBJECT_ID(@obj)
                        AND i.name = @ix;',
                N'@x INT OUTPUT, @obj NVARCHAR(200), @ix SYSNAME',
                @x = @Flag OUTPUT, @obj = @MakoTable, @ix = @IxName;

            SET @CurMode = ISNULL(@Mode, CASE WHEN @Flag > 0 THEN 'Code' ELSE 'Label' END);

            -- ---- window ---------------------------------------------------------------------
            SET @lo = @PeriodFrom;
            SET @hi = @PeriodTo;

            IF (@lo IS NULL OR @hi IS NULL)
                BEGIN
                    SET @sql = N'SELECT @mn = MIN(a.Period), @mx = MAX(a.Period)
    FROM arm.' + QUOTENAME(@Ds) + N' AS a
    WHERE a.IsDeleted = 0;';

                    SET @mn = NULL;
                    SET @mx = NULL;

                    EXEC sp_executesql @sql, N'@mn DATE OUTPUT, @mx DATE OUTPUT', @mn = @mn OUTPUT, @mx = @mx OUTPUT;

                    SET @lo = ISNULL(@lo, @mn);
                    SET @hi = ISNULL(@hi, @mx);
                END

            IF (@lo IS NULL OR @hi IS NULL)
                BEGIN
                    INSERT INTO #Result (TablePair, Issue, KeyValues, ColumnName, ArmValue, MakoValue)
                        VALUES (@Ds, 'SUMMARY', N'(arm holds no live rows - nothing compared)', @MakoTable, N'0 live arm row(s)', NULL);
                END
            ELSE
                BEGIN
                    SET @yLo = YEAR(@lo);
                    SET @yHi = YEAR(@hi);
                    SET @loYm = YEAR(@lo) * 100 + MONTH(@lo);
                    SET @hiYm = YEAR(@hi) * 100 + MONTH(@hi);

                    -- ---- per-dimension expressions ------------------------------------------
                    SET @ArmK = N'';
                    SET @ArmL = N'';
                    SET @ArmJoins = N'';
                    SET @MakoK = N'';
                    SET @MakoL = N'';
                    SET @MakoPart = N'';
                    SET @Unpivot = NULL;
                    SET @C1 = NULL;
                    SET @C2 = NULL;
                    SET @C3 = NULL;
                    SET @C4 = NULL;
                    SET @C5 = NULL;
                    SET @i = 1;

                    WHILE (@i <= 5)
                        BEGIN
                            SET @ArmCol = NULL;

                            SELECT @ArmCol = d.ArmCol,
                                   @DimId = d.DimensionId,
                                   @MakoLabel = d.MakoLabel,
                                   @MakoCode = d.MakoCode
                                FROM @Dims AS d
                                WHERE d.DatasetCode = @Ds
                                  AND d.Ord = @i;

                            IF (@ArmCol IS NULL)
                                BEGIN
                                    SET @ArmK += N', N'''' AS K' + CAST(@i AS NVARCHAR(1));
                                    SET @ArmL += N', CAST(NULL AS NVARCHAR(150)) AS L' + CAST(@i AS NVARCHAR(1));
                                    SET @MakoK += N', N'''' AS K' + CAST(@i AS NVARCHAR(1));
                                    SET @MakoL += N', CAST(NULL AS NVARCHAR(150)) AS L' + CAST(@i AS NVARCHAR(1));
                                END
                            ELSE
                                BEGIN
                                    SET @ArmJoins += N'
            LEFT JOIN arm.DimensionCode AS l' + CAST(@i AS NVARCHAR(1)) + N'
                ON  l' + CAST(@i AS NVARCHAR(1)) + N'.DatasetCode = @ds
                AND l' + CAST(@i AS NVARCHAR(1)) + N'.DimensionId = ''' + @DimId + N'''
                AND l' + CAST(@i AS NVARCHAR(1)) + N'.Code = a.' + QUOTENAME(@ArmCol);

                                    SET @ArmK += CASE
                                                     WHEN @CurMode = 'Code' THEN N', CAST(a.' + QUOTENAME(@ArmCol) + N' AS NVARCHAR(150))'
                                                     ELSE N', ISNULL(l' + CAST(@i AS NVARCHAR(1)) + N'.LabelEn, N'''')'
                                                 END + N' AS K' + CAST(@i AS NVARCHAR(1));

                                    SET @ArmL += N', l' + CAST(@i AS NVARCHAR(1)) + N'.LabelEn AS L' + CAST(@i AS NVARCHAR(1));

                                    SET @KExpr = CASE
                                                     WHEN @CurMode = 'Code' THEN N'CAST(m.' + QUOTENAME(@MakoCode) + N' AS NVARCHAR(150))'
                                                     ELSE N'ISNULL(m.' + QUOTENAME(@MakoLabel) + N', N'''')'
                                                 END;

                                    SET @MakoK += N', ' + @KExpr + N' AS K' + CAST(@i AS NVARCHAR(1));
                                    SET @MakoL += N', m.' + QUOTENAME(@MakoLabel) + N' AS L' + CAST(@i AS NVARCHAR(1));
                                    SET @MakoPart += N', ' + @KExpr;

                                    SET @Unpivot = CONCAT(@Unpivot + N', ', N'(N''', @MakoLabel, N''', ''', @DimId, N''', m.', QUOTENAME(@MakoLabel), N')');

                                    IF (@i = 1)
                                        BEGIN
                                            SET @C1 = @MakoLabel;
                                        END
                                    ELSE IF (@i = 2)
                                        BEGIN
                                            SET @C2 = @MakoLabel;
                                        END
                                    ELSE IF (@i = 3)
                                        BEGIN
                                            SET @C3 = @MakoLabel;
                                        END
                                    ELSE IF (@i = 4)
                                        BEGIN
                                            SET @C4 = @MakoLabel;
                                        END
                                    ELSE
                                        BEGIN
                                            SET @C5 = @MakoLabel;
                                        END
                                END

                            SET @i += 1;
                        END

                    SET @MakoFlags = CASE
                                         WHEN @CurMode = 'Code' THEN N'm.ObsFlag AS ObsFlag, m.ConfStatus AS ConfStatus'
                                         ELSE N'CAST(NULL AS VARCHAR(10)) AS ObsFlag, CAST(NULL AS VARCHAR(4)) AS ConfStatus'
                                     END;

                    -- ---- arm side ---------------------------------------------------------------
                    SET @sql = N'
INSERT INTO #A (Y, M, K1, K2, K3, K4, K5, L1, L2, L3, L4, L5, Value, ObsFlag, ConfStatus)
    SELECT YEAR(a.Period), MONTH(a.Period)' + @ArmK + @ArmL + N', CAST(a.ObsValue AS FLOAT), a.ObsFlag, a.ConfStatus
        FROM arm.' + QUOTENAME(@Ds) + N' AS a' + @ArmJoins + N'
        WHERE a.IsDeleted = 0
          AND a.Period BETWEEN @lo AND @hi;';

                    EXEC sp_executesql @sql, N'@ds VARCHAR(20), @lo DATE, @hi DATE', @ds = @Ds, @lo = @lo, @hi = @hi;

                    SELECT @ArmRows = COUNT_BIG(*),
                           @ArmValued = COUNT_BIG(a.Value)
                        FROM #A AS a;

                    -- ---- Mako side: the newest copy per key ---------------------------------
                    SET @sql = N'
INSERT INTO #M (Y, M, K1, K2, K3, K4, K5, L1, L2, L3, L4, L5, Value, ObsFlag, ConfStatus)
    SELECT x.Y, x.M, x.K1, x.K2, x.K3, x.K4, x.K5, x.L1, x.L2, x.L3, x.L4, x.L5, x.Value, x.ObsFlag, x.ConfStatus
        FROM (
            SELECT m.TimeYear AS Y, m.TimeMonth AS M' + @MakoK + @MakoL + N', m.Value AS Value, ' + @MakoFlags + N',
                   ROW_NUMBER() OVER (PARTITION BY m.TimeYear, m.TimeMonth' + @MakoPart + N' ORDER BY m.API_Log_Id DESC, m.Id DESC) AS Rn
                FROM ' + @MakoTable + N' AS m
                WHERE m.TimeYear BETWEEN @yLo AND @yHi
                  AND m.TimeYear * 100 + m.TimeMonth BETWEEN @loYm AND @hiYm
        ) AS x
        WHERE x.Rn = 1;';

                    EXEC sp_executesql @sql, N'@yLo INT, @yHi INT, @loYm INT, @hiYm INT',
                         @yLo = @yLo, @yHi = @yHi, @loYm = @loYm, @hiYm = @hiYm;

                    SELECT @MakoKeys = COUNT_BIG(*)
                        FROM #M;

                    SET @sql = N'SELECT @n = COUNT_BIG(*)
    FROM ' + @MakoTable + N' AS m
    WHERE m.TimeYear BETWEEN @yLo AND @yHi
      AND m.TimeYear * 100 + m.TimeMonth BETWEEN @loYm AND @hiYm;';

                    EXEC sp_executesql @sql, N'@n BIGINT OUTPUT, @yLo INT, @yHi INT, @loYm INT, @hiYm INT',
                         @n = @MakoRows OUTPUT, @yLo = @yLo, @yHi = @yHi, @loYm = @loYm, @hiYm = @hiYm;

                    -- ---- labels Mako stores that arm does not know (label mode) ---------------
                    IF (@CurMode = 'Label')
                        BEGIN
                            SET @sql = N'
INSERT INTO #Result (TablePair, Issue, KeyValues, ColumnName, ArmValue, MakoValue)
    SELECT TOP (@cap) @ds, ''UNRESOLVED_LABEL'', ISNULL(v.Label, N''(NULL)''), v.Col, NULL, CONCAT(COUNT_BIG(*), N'' Mako row(s)'')
        FROM ' + @MakoTable + N' AS m
            CROSS APPLY (
                VALUES ' + @Unpivot + N'
            ) AS v (Col, DimId, Label)
        WHERE m.TimeYear BETWEEN @yLo AND @yHi
          AND m.TimeYear * 100 + m.TimeMonth BETWEEN @loYm AND @hiYm
          AND NOT EXISTS (
                SELECT 1
                    FROM arm.DimensionCode AS d
                    WHERE d.DatasetCode = @ds
                      AND d.DimensionId = v.DimId
                      AND d.LabelEn = v.Label
              )
        GROUP BY v.Col, v.Label
        ORDER BY COUNT_BIG(*) DESC;';

                            EXEC sp_executesql @sql, N'@cap INT, @ds VARCHAR(20), @yLo INT, @yHi INT, @loYm INT, @hiYm INT',
                                 @cap = @MaxRowsPerIssue, @ds = @Ds, @yLo = @yLo, @yHi = @yHi, @loYm = @loYm, @hiYm = @hiYm;
                        END

                    -- ---- keys on one side only ------------------------------------------------
                    SELECT @MissMako = COUNT_BIG(*)
                        FROM #A AS a
                        WHERE (@CurMode = 'Code' OR a.Value IS NOT NULL)
                          AND NOT EXISTS (
                                SELECT 1
                                    FROM #M AS m
                                    WHERE m.Y = a.Y
                                      AND m.M = a.M
                                      AND m.K1 = a.K1
                                      AND m.K2 = a.K2
                                      AND m.K3 = a.K3
                                      AND m.K4 = a.K4
                                      AND m.K5 = a.K5
                              );

                    INSERT INTO #Result (TablePair, Issue, KeyValues, ColumnName, ArmValue, MakoValue)
                        SELECT TOP (@MaxRowsPerIssue) @Ds, 'MISSING_IN_MAKO',
                               CONCAT_WS(N'|', CONCAT(a.Y, N'-', RIGHT(CONCAT(N'0', a.M), 2)), NULLIF(a.K1, N''), NULLIF(a.K2, N''),
                                         NULLIF(a.K3, N''), NULLIF(a.K4, N''), NULLIF(a.K5, N'')),
                               NULL, CONVERT(NVARCHAR(256), a.Value, 3), NULL
                            FROM #A AS a
                            WHERE (@CurMode = 'Code' OR a.Value IS NOT NULL)
                              AND NOT EXISTS (
                                    SELECT 1
                                        FROM #M AS m
                                        WHERE m.Y = a.Y
                                          AND m.M = a.M
                                          AND m.K1 = a.K1
                                          AND m.K2 = a.K2
                                          AND m.K3 = a.K3
                                          AND m.K4 = a.K4
                                          AND m.K5 = a.K5
                                  )
                            ORDER BY a.Y, a.M, a.K1, a.K2, a.K3, a.K4, a.K5;

                    SELECT @MissArm = COUNT_BIG(*)
                        FROM #M AS m
                        WHERE NOT EXISTS (
                                SELECT 1
                                    FROM #A AS a
                                    WHERE a.Y = m.Y
                                      AND a.M = m.M
                                      AND a.K1 = m.K1
                                      AND a.K2 = m.K2
                                      AND a.K3 = m.K3
                                      AND a.K4 = m.K4
                                      AND a.K5 = m.K5
                              );

                    INSERT INTO #Result (TablePair, Issue, KeyValues, ColumnName, ArmValue, MakoValue)
                        SELECT TOP (@MaxRowsPerIssue) @Ds, 'MISSING_IN_ARM',
                               CONCAT_WS(N'|', CONCAT(m.Y, N'-', RIGHT(CONCAT(N'0', m.M), 2)), NULLIF(m.K1, N''), NULLIF(m.K2, N''),
                                         NULLIF(m.K3, N''), NULLIF(m.K4, N''), NULLIF(m.K5, N'')),
                               NULL, NULL, CONVERT(NVARCHAR(256), m.Value, 3)
                            FROM #M AS m
                            WHERE NOT EXISTS (
                                    SELECT 1
                                        FROM #A AS a
                                        WHERE a.Y = m.Y
                                          AND a.M = m.M
                                          AND a.K1 = m.K1
                                          AND a.K2 = m.K2
                                          AND a.K3 = m.K3
                                          AND a.K4 = m.K4
                                          AND a.K5 = m.K5
                                  )
                            ORDER BY m.Y, m.M, m.K1, m.K2, m.K3, m.K4, m.K5;

                    -- ---- column differences on key-matched rows -------------------------------
                    INSERT INTO #D (KeyValues, ColumnName, ArmValue, MakoValue)
                        SELECT CONCAT_WS(N'|', CONCAT(a.Y, N'-', RIGHT(CONCAT(N'0', a.M), 2)), NULLIF(a.K1, N''), NULLIF(a.K2, N''),
                                         NULLIF(a.K3, N''), NULLIF(a.K4, N''), NULLIF(a.K5, N'')),
                               v.ColumnName, v.ArmValue, v.MakoValue
                            FROM #A AS a
                                JOIN #M AS m
                                    ON  m.Y = a.Y
                                    AND m.M = a.M
                                    AND m.K1 = a.K1
                                    AND m.K2 = a.K2
                                    AND m.K3 = a.K3
                                    AND m.K4 = a.K4
                                    AND m.K5 = a.K5
                                CROSS APPLY (
                                    VALUES
                                        (N'Value', CONVERT(NVARCHAR(256), a.Value, 3), CONVERT(NVARCHAR(256), m.Value, 3),
                                         CASE
                                             WHEN a.Value IS NULL AND m.Value IS NULL THEN 0
                                             WHEN a.Value IS NULL OR m.Value IS NULL THEN 1
                                             WHEN a.Value <> m.Value THEN 1
                                             ELSE 0
                                         END),
                                        (N'ObsFlag', CONVERT(NVARCHAR(256), a.ObsFlag), CONVERT(NVARCHAR(256), m.ObsFlag),
                                         CASE
                                             WHEN @CurMode <> 'Code' THEN 0
                                             WHEN ISNULL(a.ObsFlag, '') COLLATE Latin1_General_BIN2 = ISNULL(m.ObsFlag, '') THEN 0
                                             ELSE 1
                                         END),
                                        (N'ConfStatus', CONVERT(NVARCHAR(256), a.ConfStatus), CONVERT(NVARCHAR(256), m.ConfStatus),
                                         CASE
                                             WHEN @CurMode <> 'Code' THEN 0
                                             WHEN ISNULL(a.ConfStatus, '') COLLATE Latin1_General_BIN2 = ISNULL(m.ConfStatus, '') THEN 0
                                             ELSE 1
                                         END),
                                        (ISNULL(@C1, N'L1'), a.L1, m.L1,
                                         CASE
                                             WHEN @CurMode <> 'Code' OR @C1 IS NULL THEN 0
                                             WHEN ISNULL(a.L1, N'') COLLATE Latin1_General_BIN2 = ISNULL(m.L1, N'') THEN 0
                                             ELSE 1
                                         END),
                                        (ISNULL(@C2, N'L2'), a.L2, m.L2,
                                         CASE
                                             WHEN @CurMode <> 'Code' OR @C2 IS NULL THEN 0
                                             WHEN ISNULL(a.L2, N'') COLLATE Latin1_General_BIN2 = ISNULL(m.L2, N'') THEN 0
                                             ELSE 1
                                         END),
                                        (ISNULL(@C3, N'L3'), a.L3, m.L3,
                                         CASE
                                             WHEN @CurMode <> 'Code' OR @C3 IS NULL THEN 0
                                             WHEN ISNULL(a.L3, N'') COLLATE Latin1_General_BIN2 = ISNULL(m.L3, N'') THEN 0
                                             ELSE 1
                                         END),
                                        (ISNULL(@C4, N'L4'), a.L4, m.L4,
                                         CASE
                                             WHEN @CurMode <> 'Code' OR @C4 IS NULL THEN 0
                                             WHEN ISNULL(a.L4, N'') COLLATE Latin1_General_BIN2 = ISNULL(m.L4, N'') THEN 0
                                             ELSE 1
                                         END),
                                        (ISNULL(@C5, N'L5'), a.L5, m.L5,
                                         CASE
                                             WHEN @CurMode <> 'Code' OR @C5 IS NULL THEN 0
                                             WHEN ISNULL(a.L5, N'') COLLATE Latin1_General_BIN2 = ISNULL(m.L5, N'') THEN 0
                                             ELSE 1
                                         END)
                                ) AS v (ColumnName, ArmValue, MakoValue, IsDiff)
                            WHERE v.IsDiff = 1
                            ORDER BY a.Y, a.M, a.K1, a.K2, a.K3, a.K4, a.K5;

                    SET @Diffs = @@ROWCOUNT;

                    INSERT INTO #Result (TablePair, Issue, KeyValues, ColumnName, ArmValue, MakoValue)
                        SELECT TOP (@MaxRowsPerIssue) @Ds, 'VALUE_DIFF', d.KeyValues, d.ColumnName, d.ArmValue, d.MakoValue
                            FROM #D AS d
                            ORDER BY d.Seq;

                    -- ---- summary --------------------------------------------------------------
                    INSERT INTO #Result (TablePair, Issue, KeyValues, ColumnName, ArmValue, MakoValue)
                        VALUES (@Ds, 'SUMMARY',
                                CONCAT(@CurMode, N' mode, periods ', CONVERT(CHAR(7), @lo, 23), N'..', CONVERT(CHAR(7), @hi, 23)),
                                @MakoTable,
                                CONCAT(@ArmRows, N' live arm row(s), ', @ArmRows - @ArmValued, N' of them status-only',
                                       CASE WHEN @CurMode = 'Label' THEN N' (not listed as MISSING_IN_MAKO in label mode)' ELSE N'' END),
                                CONCAT(@MakoRows, N' Mako row(s), ', @MakoKeys, N' distinct key(s); MISSING_IN_MAKO ', @MissMako,
                                       N', MISSING_IN_ARM ', @MissArm, N', VALUE_DIFF ', @Diffs));
                END

            FETCH NEXT FROM ds_cur
                INTO @Ord, @Ds;
        END

    CLOSE ds_cur;
    DEALLOCATE ds_cur;

    SELECT r.TablePair, r.Issue, r.KeyValues, r.ColumnName, r.ArmValue, r.MakoValue
        FROM #Result AS r
        ORDER BY r.TablePair,
                 CASE r.Issue WHEN 'SUMMARY' THEN 0 WHEN 'UNRESOLVED_LABEL' THEN 1 ELSE 2 END,
                 r.Issue,
                 r.Seq;
END
GO
