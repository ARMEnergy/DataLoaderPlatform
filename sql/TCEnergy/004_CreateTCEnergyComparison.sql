USE [TCEnergy];
GO

-- =====================================================================================
-- TCEnergy 004 - arm.usp_CompareArmToMako (design P9, §8.5, §10 step 5 gate G-T1)
--
-- WHERE IT RUNS    ARMH-OPSDB01 / database TCEnergy. The proc READS Mako; it never writes it.
--                  Every Mako reference is dynamic SQL, so creating the proc does not depend on
--                  Mako's shape (it works before and after H1-H4).
-- WHAT IT CHANGES  CREATE OR ALTER of arm.usp_CompareArmToMako. Nothing else.
-- ORDER (§10)      Step 2, after 003. Used daily in the shadow (step 5), as gate G-T1, and
--                  after the switch (step 9). Dropped later with the legacy objects (step 11).
-- RE-RUNNABLE      Yes. REVERT: DROP PROCEDURE arm.usp_CompareArmToMako.
--
-- R4: the arm side is the four arm.vw_Mako_* views (003) - exactly what the merges write.
--   GasDaySummary  arm.vw_Mako_GasDaySummary  vs Mako.vendor.TC_Energy_Gas_Day_Summary
--                  key (ReportDate, Group, Category); Value with a RELATIVE tolerance of 1e-6
--                  (legacy values went through single precision, L16-4)
--   GpMmcf         arm.vw_Mako_NgtlGpMmcf     vs Mako.canada.NGTL_GP_MMCF
--                  key (ReportDate, VolumeSummary); ProratedNOM, ExtrapolatedVOL, [800NOM] exact
--   NgtlE6M3       arm.vw_Mako_NgtlE6M3       vs Mako.canada.TC_Energy_NGTL_E6M3
--                  key ScheduledDate; the 24 numeric columns exact (the text columns and
--                  PublishedAt exist in Mako only after H2 and are written by the merge alone)
--   NgtlOutages    arm.vw_Mako_NgtlOutages    vs Mako.canada.TC_Energy_NGTL_Outages
--                  key GasDay; live arm rows only; 26 columns exact (descriptions BIN2).
--                  Until H3, FT-D and heat value differ by exactly x28.316846592 (L25-1).
--
-- Output: one result set in the shape of arm.usp_CompareArmToDbo -
--   (TablePair, Issue, KeyValues, ColumnName, ArmValue, MakoValue) - plus a trailing DayBlock:
--   SUMMARY          per pair: window, Mako table, row counts and the uncapped issue counts
--   MISSING_IN_MAKO  an arm key absent from the Mako table (within the window)
--   MISSING_IN_ARM   a Mako key with no arm row (within the window)
--   VALUE_DIFF       one row per differing column of a key-matched pair. For GpMmcf, DayBlock
--                    classifies the cell's (as-of, column) block across all labels:
--                      VERSION   some cell of the block differs by more than 1 MMcf / 0.1 TJ
--                                (the two loads hold different report versions, §13a item 3)
--                      ROUNDING  every cell of the block is within +-1 MMcf / 0.1 TJ
--                      L23-3     arm NULL vs Mako 0 - a fabricated zero, expected until H4
--   GATE             GpMmcf only: gate G-T1 (§10 step 5), one row per criterion;
--                    ColumnName = PASS / FAIL / INFO, ArmValue = measured, MakoValue = limit
--   VERSION_DAY      GpMmcf only: each as-of date holding a VERSION block - G-T1's output, the
--                    days whose legacy HTML values the switch replaces (TC13 sign-off list)
--
-- Parameters
--   @Date / @DateTo  window on the pair's date (ReportDate / ScheduledDate / GasDay). @Date alone
--                    = one day. Both NULL = the arm view's own MIN..MAX - for GpMmcf that is the
--                    full overlap, which is how G-T1 is run:
--                      EXEC arm.usp_CompareArmToMako @TablePair = N'GpMmcf', @ShadowFrom = '<first shadow as-of>';
--   @TablePair       GasDaySummary | GpMmcf | NgtlE6M3 | NgtlOutages; NULL = all four.
--   @ShadowFrom      G-T1 criterion 2: the first as-of date both legacy #23 and arm read as
--                    finals inside the shadow. Cells on or after it must not differ at all;
--                    the criterion-3 baseline counts only the cells before it.
-- TC13: as-of dates listed in arm.GpMmcfLegacyKeepAsOf are excluded on BOTH sides of GpMmcf
-- (the view omits them; this proc filters Mako), and SUMMARY says how many.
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
            @valueList  NVARCHAR(MAX),
            @Ord        INT,
            @Pair       SYSNAME,
            @ArmView    NVARCHAR(200),
            @MakoTable  NVARCHAR(200),
            @ArmDate    NVARCHAR(100),
            @MakoDate   NVARCHAR(100),
            @ArmFilter  NVARCHAR(400),
            @MakoFilter NVARCHAR(400),
            @KeyJoin    NVARCHAR(1000),
            @KeyExprA   NVARCHAR(1000),
            @KeyExprM   NVARCHAR(1000),
            @LabelExprA NVARCHAR(200),
            @lo         DATE,
            @hi         DATE,
            @ArmRows    BIGINT,
            @MakoRows   BIGINT,
            @MissMako   BIGINT,
            @MissArm    BIGINT,
            @Diffs      BIGINT,
            @GpMissArm  BIGINT,
            @GpMissMako BIGINT,
            @Kept       INT;

    IF (@TablePair IS NOT NULL AND @TablePair NOT IN (N'GasDaySummary', N'GpMmcf', N'NgtlE6M3', N'NgtlOutages'))
        BEGIN
            THROW 51610, N'arm.usp_CompareArmToMako: @TablePair must be GasDaySummary, GpMmcf, NgtlE6M3, NgtlOutages or NULL.', 1;
        END

    IF (@MaxRowsPerIssue IS NULL OR @MaxRowsPerIssue < 1)
        BEGIN
            SET @MaxRowsPerIssue = 1000;
        END

    IF (@Date IS NULL AND @DateTo IS NOT NULL)
        BEGIN
            THROW 51610, N'arm.usp_CompareArmToMako: @DateTo needs @Date.', 1;
        END

    SELECT @Kept = COUNT(*)
        FROM arm.GpMmcfLegacyKeepAsOf;

    -- ---- pairs ---------------------------------------------------------------------------
    DECLARE @Pairs TABLE
    (
        Ord        INT            NOT NULL PRIMARY KEY,
        Pair       SYSNAME        NOT NULL,
        ArmView    NVARCHAR(200)  NOT NULL,
        MakoTable  NVARCHAR(200)  NOT NULL,
        ArmDate    NVARCHAR(100)  NOT NULL,
        MakoDate   NVARCHAR(100)  NOT NULL,
        ArmFilter  NVARCHAR(400)  NOT NULL,
        MakoFilter NVARCHAR(400)  NOT NULL,
        KeyJoin    NVARCHAR(1000) NOT NULL,
        KeyExprA   NVARCHAR(1000) NOT NULL,
        KeyExprM   NVARCHAR(1000) NOT NULL,
        LabelExprA NVARCHAR(200)  NOT NULL
    );

    INSERT INTO @Pairs (Ord, Pair, ArmView, MakoTable, ArmDate, MakoDate, ArmFilter, MakoFilter, KeyJoin, KeyExprA, KeyExprM, LabelExprA)
        VALUES
            (1, N'GasDaySummary', N'arm.vw_Mako_GasDaySummary', N'Mako.vendor.TC_Energy_Gas_Day_Summary',
             N'a.ReportDate', N'd.ReportDate',
             N'',
             N'',
             N'd.ReportDate = a.ReportDate AND d.[Group] = a.[Group] AND d.Category = a.Category',
             N'CONCAT(CONVERT(CHAR(10), a.ReportDate, 23), N''|'', a.[Group], N''|'', a.Category)',
             N'CONCAT(CONVERT(CHAR(10), d.ReportDate, 23), N''|'', d.[Group], N''|'', d.Category)',
             N'NULL'),
            (2, N'GpMmcf', N'arm.vw_Mako_NgtlGpMmcf', N'Mako.canada.NGTL_GP_MMCF',
             N'a.ReportDate', N'd.ReportDate',
             N'',
             N' AND NOT EXISTS (SELECT 1 FROM arm.GpMmcfLegacyKeepAsOf AS k WHERE k.ReportDate = d.ReportDate)',   -- TC13
             N'd.ReportDate = a.ReportDate AND d.VolumeSummary = a.VolumeSummary',
             N'CONCAT(CONVERT(CHAR(10), a.ReportDate, 23), N''|'', a.VolumeSummary)',
             N'CONCAT(CONVERT(CHAR(10), d.ReportDate, 23), N''|'', d.VolumeSummary)',
             N'a.VolumeSummary'),
            (3, N'NgtlE6M3', N'arm.vw_Mako_NgtlE6M3', N'Mako.canada.TC_Energy_NGTL_E6M3',
             N'a.ScheduledDate', N'd.ScheduledDate',
             N'',
             N'',
             N'd.ScheduledDate = a.ScheduledDate',
             N'CONVERT(NVARCHAR(10), a.ScheduledDate, 23)',
             N'CONVERT(NVARCHAR(10), d.ScheduledDate, 23)',
             N'NULL'),
            (4, N'NgtlOutages', N'arm.vw_Mako_NgtlOutages', N'Mako.canada.TC_Energy_NGTL_Outages',
             N'a.GasDay', N'd.GasDay',
             N' AND a.IsDeleted = 0',
             N'',
             N'd.GasDay = a.GasDay',
             N'CONVERT(NVARCHAR(10), a.GasDay, 23)',
             N'CONVERT(NVARCHAR(10), d.GasDay, 23)',
             N'NULL');

    IF (@TablePair IS NOT NULL)
        BEGIN
            DELETE FROM @Pairs
                WHERE Pair <> @TablePair;
        END

    -- ---- value columns: Mako column, arm expression, Mako expression ----------------------
    -- IsNum 1 = compared as FLOAT (RelTol 1 = relative 1e-6, else exact); 0 = text, BIN2.
    DECLARE @Cols TABLE
    (
        Pair     SYSNAME       NOT NULL,
        Ord      INT           NOT NULL,
        ColName  SYSNAME       NOT NULL,
        ArmExpr  NVARCHAR(400) NOT NULL,
        MakoExpr NVARCHAR(400) NOT NULL,
        IsNum    BIT           NOT NULL,
        RelTol   BIT           NOT NULL,
        PRIMARY KEY (Pair, Ord)
    );

    INSERT INTO @Cols (Pair, Ord, ColName, ArmExpr, MakoExpr, IsNum, RelTol)
        VALUES
            (N'GasDaySummary',  1, N'Value',                 N'a.Value',                 N'd.Value',                 1, 1),

            (N'GpMmcf',         1, N'ProratedNOM',           N'a.ProratedNOM',           N'd.ProratedNOM',           1, 0),
            (N'GpMmcf',         2, N'ExtrapolatedVOL',       N'a.ExtrapolatedVOL',       N'd.ExtrapolatedVOL',       1, 0),
            (N'GpMmcf',         3, N'800NOM',                N'a.[800NOM]',              N'd.[800NOM]',              1, 0),

            (N'NgtlE6M3',       1, N'EgatCGD',               N'a.EgatCGD',               N'd.EgatCGD',               1, 0),
            (N'NgtlE6M3',       2, N'EgatCGDFT',             N'a.EgatCGDFT',             N'd.EgatCGDFT',             1, 0),
            (N'NgtlE6M3',       3, N'EgatCGDIT',             N'a.EgatCGDIT',             N'd.EgatCGDIT',             1, 0),
            (N'NgtlE6M3',       4, N'EgatNGD',               N'a.EgatNGD',               N'd.EgatNGD',               1, 0),
            (N'NgtlE6M3',       5, N'FoothillsSkCGD',        N'a.FoothillsSkCGD',        N'd.FoothillsSkCGD',        1, 0),
            (N'NgtlE6M3',       6, N'FoothillsSkCGDFT',      N'a.FoothillsSkCGDFT',      N'd.FoothillsSkCGDFT',      1, 0),
            (N'NgtlE6M3',       7, N'FoothillsSkCGDIT',      N'a.FoothillsSkCGDIT',      N'd.FoothillsSkCGDIT',      1, 0),
            (N'NgtlE6M3',       8, N'FoothillsSkNGD',        N'a.FoothillsSkNGD',        N'd.FoothillsSkNGD',        1, 0),
            (N'NgtlE6M3',       9, N'WgatCGD',               N'a.WgatCGD',               N'd.WgatCGD',               1, 0),
            (N'NgtlE6M3',      10, N'WgatCGDFT',             N'a.WgatCGDFT',             N'd.WgatCGDFT',             1, 0),
            (N'NgtlE6M3',      11, N'WgatCGDIT',             N'a.WgatCGDIT',             N'd.WgatCGDIT',             1, 0),
            (N'NgtlE6M3',      12, N'WgatNGD',               N'a.WgatNGD',               N'd.WgatNGD',               1, 0),
            (N'NgtlE6M3',      13, N'FoothillsBcCGD',        N'a.FoothillsBcCGD',        N'd.FoothillsBcCGD',        1, 0),
            (N'NgtlE6M3',      14, N'FoothillsBcCGDFT',      N'a.FoothillsBcCGDFT',      N'd.FoothillsBcCGDFT',      1, 0),
            (N'NgtlE6M3',      15, N'FoothillsBcCGDIT',      N'a.FoothillsBcCGDIT',      N'd.FoothillsBcCGDIT',      1, 0),
            (N'NgtlE6M3',      16, N'FoothillsBcNGD',        N'a.FoothillsBcNGD',        N'd.FoothillsBcNGD',        1, 0),
            (N'NgtlE6M3',      17, N'NedaCGD',               N'a.NedaCGD',               N'd.NedaCGD',               1, 0),
            (N'NgtlE6M3',      18, N'NedaCGDFT',             N'a.NedaCGDFT',             N'd.NedaCGDFT',             1, 0),
            (N'NgtlE6M3',      19, N'NedaCGDIT',             N'a.NedaCGDIT',             N'd.NedaCGDIT',             1, 0),
            (N'NgtlE6M3',      20, N'NedaNGD',               N'a.NedaNGD',               N'd.NedaNGD',               1, 0),
            (N'NgtlE6M3',      21, N'UsjrCGD',               N'a.UsjrCGD',               N'd.UsjrCGD',               1, 0),
            (N'NgtlE6M3',      22, N'UsjrCGDFT',             N'a.UsjrCGDFT',             N'd.UsjrCGDFT',             1, 0),
            (N'NgtlE6M3',      23, N'UsjrCGDIT',             N'a.UsjrCGDIT',             N'd.UsjrCGDIT',             1, 0),
            (N'NgtlE6M3',      24, N'UsjrNGD',               N'a.UsjrNGD',               N'd.UsjrNGD',               1, 0),

            (N'NgtlOutages',    1, N'USJRActualFlow',        N'a.USJRActualFlow',        N'd.USJRActualFlow',        1, 0),
            (N'NgtlOutages',    2, N'USJRBaseCapability',    N'a.USJRBaseCapability',    N'd.USJRBaseCapability',    1, 0),
            (N'NgtlOutages',    3, N'USJROutageCapability',  N'a.USJROutageCapability',  N'd.USJROutageCapability',  1, 0),
            (N'NgtlOutages',    4, N'USJRImpact',            N'a.USJRImpact',            N'd.USJRImpact',            1, 0),
            (N'NgtlOutages',    5, N'USJROutageDescription', N'a.USJROutageDescription', N'd.USJROutageDescription', 0, 0),
            (N'NgtlOutages',    6, N'USJRAssumedHeatValue',  N'a.USJRAssumedHeatValue',  N'd.USJRAssumedHeatValue',  1, 0),
            (N'NgtlOutages',    7, N'ABBCFTD',               N'a.ABBCFTD',               N'd.ABBCFTD',               1, 0),
            (N'NgtlOutages',    8, N'ABBCActualFlow',        N'a.ABBCActualFlow',        N'd.ABBCActualFlow',        1, 0),
            (N'NgtlOutages',    9, N'ABBCBaseCapability',    N'a.ABBCBaseCapability',    N'd.ABBCBaseCapability',    1, 0),
            (N'NgtlOutages',   10, N'ABBCOutageCapability',  N'a.ABBCOutageCapability',  N'd.ABBCOutageCapability',  1, 0),
            (N'NgtlOutages',   11, N'ABBCImpact',            N'a.ABBCImpact',            N'd.ABBCImpact',            1, 0),
            (N'NgtlOutages',   12, N'ABBCOutageDescription', N'a.ABBCOutageDescription', N'd.ABBCOutageDescription', 0, 0),
            (N'NgtlOutages',   13, N'ABBCAssumedHeatValue',  N'a.ABBCAssumedHeatValue',  N'd.ABBCAssumedHeatValue',  1, 0),
            (N'NgtlOutages',   14, N'EGATFTD',               N'a.EGATFTD',               N'd.EGATFTD',               1, 0),
            (N'NgtlOutages',   15, N'EGATActualFlow',        N'a.EGATActualFlow',        N'd.EGATActualFlow',        1, 0),
            (N'NgtlOutages',   16, N'EGATBaseCapability',    N'a.EGATBaseCapability',    N'd.EGATBaseCapability',    1, 0),
            (N'NgtlOutages',   17, N'EGATOutageCapability',  N'a.EGATOutageCapability',  N'd.EGATOutageCapability',  1, 0),
            (N'NgtlOutages',   18, N'EGATImpact',            N'a.EGATImpact',            N'd.EGATImpact',            1, 0),
            (N'NgtlOutages',   19, N'EGATOutageDescription', N'a.EGATOutageDescription', N'd.EGATOutageDescription', 0, 0),
            (N'NgtlOutages',   20, N'EGATAssumedHeatValue',  N'a.EGATAssumedHeatValue',  N'd.EGATAssumedHeatValue',  1, 0),
            (N'NgtlOutages',   21, N'OSDAActualFlow',        N'a.OSDAActualFlow',        N'd.OSDAActualFlow',        1, 0),
            (N'NgtlOutages',   22, N'OSDABaseCapability',    N'a.OSDABaseCapability',    N'd.OSDABaseCapability',    1, 0),
            (N'NgtlOutages',   23, N'OSDAOutageCapability',  N'a.OSDAOutageCapability',  N'd.OSDAOutageCapability',  1, 0),
            (N'NgtlOutages',   24, N'OSDAImpact',            N'a.OSDAImpact',            N'd.OSDAImpact',            1, 0),
            (N'NgtlOutages',   25, N'OSDAOutageDescription', N'a.OSDAOutageDescription', N'd.OSDAOutageDescription', 0, 0),
            (N'NgtlOutages',   26, N'OSDAAssumedHeatValue',  N'a.OSDAAssumedHeatValue',  N'd.OSDAAssumedHeatValue',  1, 0);

    CREATE TABLE #Result
    (
        Seq        INT           IDENTITY(1, 1) NOT NULL,
        TablePair  NVARCHAR(128) COLLATE DATABASE_DEFAULT NOT NULL,
        Issue      VARCHAR(16)   NOT NULL,
        KeyValues  NVARCHAR(512) COLLATE DATABASE_DEFAULT NULL,
        ColumnName NVARCHAR(128) COLLATE DATABASE_DEFAULT NULL,
        ArmValue   NVARCHAR(256) COLLATE DATABASE_DEFAULT NULL,
        MakoValue  NVARCHAR(256) COLLATE DATABASE_DEFAULT NULL,
        DayBlock   VARCHAR(10)   NULL
    );

    -- Every differing cell, uncapped (G-T1 needs the full counts; ~86k cells is the ceiling).
    CREATE TABLE #Diff
    (
        Pair       NVARCHAR(128) COLLATE DATABASE_DEFAULT NOT NULL,
        KeyValues  NVARCHAR(512) COLLATE DATABASE_DEFAULT NOT NULL,
        KeyDate    DATE          NOT NULL,
        KeyLabel   VARCHAR(150)  COLLATE DATABASE_DEFAULT NULL,
        ColumnName NVARCHAR(128) COLLATE DATABASE_DEFAULT NOT NULL,
        ArmValue   NVARCHAR(256) COLLATE DATABASE_DEFAULT NULL,
        MakoValue  NVARCHAR(256) COLLATE DATABASE_DEFAULT NULL,
        ArmNum     FLOAT         NULL,
        MakoNum    FLOAT         NULL,
        Scale      TINYINT       NULL,
        DayBlock   VARCHAR(10)   NULL
    );

    DECLARE pair_cur CURSOR LOCAL FAST_FORWARD FOR
        SELECT p.Ord, p.Pair, p.ArmView, p.MakoTable, p.ArmDate, p.MakoDate, p.ArmFilter, p.MakoFilter,
               p.KeyJoin, p.KeyExprA, p.KeyExprM, p.LabelExprA
            FROM @Pairs AS p
            ORDER BY p.Ord;

    OPEN pair_cur;

    FETCH NEXT FROM pair_cur
        INTO @Ord, @Pair, @ArmView, @MakoTable, @ArmDate, @MakoDate, @ArmFilter, @MakoFilter, @KeyJoin, @KeyExprA, @KeyExprM, @LabelExprA;

    WHILE (@@FETCH_STATUS = 0)
        BEGIN
            -- ---- window -------------------------------------------------------------------
            SET @lo = NULL;
            SET @hi = NULL;

            IF (@Date IS NOT NULL)
                BEGIN
                    SET @lo = @Date;
                    SET @hi = ISNULL(@DateTo, @Date);
                END
            ELSE
                BEGIN
                    SET @sql = N'SELECT @outLo = MIN(' + @ArmDate + N'), @outHi = MAX(' + @ArmDate + N')
    FROM ' + @ArmView + N' AS a
    WHERE 1 = 1' + @ArmFilter + N';';
                    EXEC sp_executesql @sql, N'@outLo DATE OUTPUT, @outHi DATE OUTPUT', @outLo = @lo OUTPUT, @outHi = @hi OUTPUT;
                END

            IF (@lo IS NULL)
                BEGIN
                    INSERT INTO #Result (TablePair, Issue, KeyValues, ColumnName, ArmValue, MakoValue)
                        VALUES (@Pair, 'SUMMARY', N'(arm holds no rows - nothing compared)', @MakoTable, N'0 arm row(s)', NULL);
                END
            ELSE
                BEGIN
                    -- ---- keys present on one side only (capped rows, uncapped counts) ----------
                    SET @sql = N'
INSERT INTO #Result (TablePair, Issue, KeyValues, ColumnName, ArmValue, MakoValue)
    SELECT TOP (@cap) @pair, ''MISSING_IN_MAKO'', ' + @KeyExprA + N', NULL, NULL, NULL
        FROM ' + @ArmView + N' AS a
        WHERE 1 = 1' + @ArmFilter + N'
          AND ' + @ArmDate + N' BETWEEN @lo AND @hi
          AND NOT EXISTS (
                SELECT 1
                    FROM ' + @MakoTable + N' AS d
                    WHERE ' + @KeyJoin + N'
              )
        ORDER BY ' + @ArmDate + N';

SELECT @outMissMako = COUNT_BIG(*)
    FROM ' + @ArmView + N' AS a
    WHERE 1 = 1' + @ArmFilter + N'
      AND ' + @ArmDate + N' BETWEEN @lo AND @hi
      AND NOT EXISTS (
            SELECT 1
                FROM ' + @MakoTable + N' AS d
                WHERE ' + @KeyJoin + N'
          );

INSERT INTO #Result (TablePair, Issue, KeyValues, ColumnName, ArmValue, MakoValue)
    SELECT TOP (@cap) @pair, ''MISSING_IN_ARM'', ' + @KeyExprM + N', NULL, NULL, NULL
        FROM ' + @MakoTable + N' AS d
        WHERE ' + @MakoDate + N' BETWEEN @lo AND @hi' + @MakoFilter + N'
          AND NOT EXISTS (
                SELECT 1
                    FROM ' + @ArmView + N' AS a
                    WHERE 1 = 1' + @ArmFilter + N'
                      AND ' + @KeyJoin + N'
              )
        ORDER BY ' + @MakoDate + N';

SELECT @outMissArm = COUNT_BIG(*)
    FROM ' + @MakoTable + N' AS d
    WHERE ' + @MakoDate + N' BETWEEN @lo AND @hi' + @MakoFilter + N'
      AND NOT EXISTS (
            SELECT 1
                FROM ' + @ArmView + N' AS a
                WHERE 1 = 1' + @ArmFilter + N'
                  AND ' + @KeyJoin + N'
          );';

                    EXEC sp_executesql @sql,
                         N'@cap INT, @pair SYSNAME, @lo DATE, @hi DATE, @outMissMako BIGINT OUTPUT, @outMissArm BIGINT OUTPUT',
                         @cap = @MaxRowsPerIssue, @pair = @Pair, @lo = @lo, @hi = @hi,
                         @outMissMako = @MissMako OUTPUT, @outMissArm = @MissArm OUTPUT;

                    -- Exact (uncapped) counts for gate G-T1 criterion 1.
                    IF (@Pair = N'GpMmcf')
                        BEGIN
                            SET @GpMissArm = @MissArm;
                            SET @GpMissMako = @MissMako;
                        END

                    -- ---- column differences on key-matched rows, uncapped, into #Diff ----------
                    SET @valueList = NULL;

                    SELECT @valueList = STRING_AGG(CAST(
                               N'(N''' + c.ColName + N''', '
                             + CASE
                                   WHEN c.IsNum = 1 THEN N'CONVERT(NVARCHAR(256), CAST(' + c.ArmExpr + N' AS FLOAT), 3), '
                                                       + N'CONVERT(NVARCHAR(256), CAST(' + c.MakoExpr + N' AS FLOAT), 3), '
                                                       + N'CAST(' + c.ArmExpr + N' AS FLOAT), CAST(' + c.MakoExpr + N' AS FLOAT), '
                                   ELSE N'CONVERT(NVARCHAR(256), ' + c.ArmExpr + N'), CONVERT(NVARCHAR(256), ' + c.MakoExpr + N'), '
                                      + N'CAST(NULL AS FLOAT), CAST(NULL AS FLOAT), '
                               END
                             + N'CASE WHEN (' + c.ArmExpr + N') IS NULL AND (' + c.MakoExpr + N') IS NULL THEN 0 '
                             + N'WHEN (' + c.ArmExpr + N') IS NULL OR (' + c.MakoExpr + N') IS NULL THEN 1 '
                             + N'WHEN '
                             + CASE
                                   WHEN c.IsNum = 1 AND c.RelTol = 1 THEN N'ABS((' + c.ArmExpr + N') - (' + c.MakoExpr + N')) > 1E-6 * '
                                                                        + N'CASE WHEN ABS(' + c.ArmExpr + N') > ABS(' + c.MakoExpr + N') '
                                                                        + N'THEN ABS(' + c.ArmExpr + N') ELSE ABS(' + c.MakoExpr + N') END'
                                   WHEN c.IsNum = 1 THEN N'(' + c.ArmExpr + N') <> (' + c.MakoExpr + N')'
                                   ELSE N'(' + c.ArmExpr + N') COLLATE Latin1_General_BIN2 <> (' + c.MakoExpr + N')'
                               END
                             + N' THEN 1 ELSE 0 END)'
                           AS NVARCHAR(MAX)), N',' + NCHAR(13) + NCHAR(10)) WITHIN GROUP (ORDER BY c.Ord)
                        FROM @Cols AS c
                        WHERE c.Pair = @Pair;

                    SET @sql = N'
INSERT INTO #Diff (Pair, KeyValues, KeyDate, KeyLabel, ColumnName, ArmValue, MakoValue, ArmNum, MakoNum)
    SELECT @pair, ' + @KeyExprA + N', ' + @ArmDate + N', ' + @LabelExprA + N', v.ColumnName, v.ArmValue, v.MakoValue, v.ArmNum, v.MakoNum
        FROM ' + @ArmView + N' AS a
            JOIN ' + @MakoTable + N' AS d
                ON ' + @KeyJoin + N'
            CROSS APPLY (
                VALUES
' + @valueList + N'
            ) AS v (ColumnName, ArmValue, MakoValue, ArmNum, MakoNum, IsDiff)
        WHERE 1 = 1' + @ArmFilter + N'
          AND ' + @ArmDate + N' BETWEEN @lo AND @hi
          AND v.IsDiff = 1;';

                    EXEC sp_executesql @sql,
                         N'@pair SYSNAME, @lo DATE, @hi DATE',
                         @pair = @Pair, @lo = @lo, @hi = @hi;

                    SELECT @Diffs = COUNT_BIG(*)
                        FROM #Diff
                        WHERE Pair = @Pair;

                    -- ---- summary ----------------------------------------------------------
                    SET @sql = N'SELECT @out = COUNT_BIG(*)
    FROM ' + @ArmView + N' AS a
    WHERE 1 = 1' + @ArmFilter + N'
      AND ' + @ArmDate + N' BETWEEN @lo AND @hi;';
                    EXEC sp_executesql @sql, N'@out BIGINT OUTPUT, @lo DATE, @hi DATE', @out = @ArmRows OUTPUT, @lo = @lo, @hi = @hi;

                    SET @sql = N'SELECT @out = COUNT_BIG(*)
    FROM ' + @MakoTable + N' AS d
    WHERE ' + @MakoDate + N' BETWEEN @lo AND @hi' + @MakoFilter + N';';
                    EXEC sp_executesql @sql, N'@out BIGINT OUTPUT, @lo DATE, @hi DATE', @out = @MakoRows OUTPUT, @lo = @lo, @hi = @hi;

                    INSERT INTO #Result (TablePair, Issue, KeyValues, ColumnName, ArmValue, MakoValue)
                        VALUES (@Pair, 'SUMMARY',
                                CONCAT(SUBSTRING(@ArmDate, 3, 100), N' ', CONVERT(CHAR(10), @lo, 23), N'..', CONVERT(CHAR(10), @hi, 23),
                                       CASE
                                           WHEN @Pair = N'GpMmcf' THEN CONCAT(N' (TC13: ', @Kept, N' as-of date(s) kept as legacy, excluded on both sides)')
                                           ELSE N''
                                       END),
                                @MakoTable,
                                CONCAT(@ArmRows, N' arm row(s)'),
                                CONCAT(@MakoRows, N' Mako row(s); MISSING_IN_MAKO ', @MissMako, N', MISSING_IN_ARM ', @MissArm,
                                       N', VALUE_DIFF cells ', @Diffs));
                END

            FETCH NEXT FROM pair_cur
                INTO @Ord, @Pair, @ArmView, @MakoTable, @ArmDate, @MakoDate, @ArmFilter, @MakoFilter, @KeyJoin, @KeyExprA, @KeyExprM, @LabelExprA;
        END

    CLOSE pair_cur;
    DEALLOCATE pair_cur;

    -- =====================================================================================
    -- GpMmcf: DAY_BLOCK classification and gate G-T1 (§8.5, §10 step 5)
    -- =====================================================================================
    IF (EXISTS (
            SELECT 1
                FROM @Pairs
                WHERE Pair = N'GpMmcf'
        ))
        BEGIN
            UPDATE x
                SET x.Scale = f.GpMmcfScale
                FROM #Diff AS x
                    JOIN arm.GdsrField AS f
                        ON f.GpMmcfLabel = x.KeyLabel
                WHERE x.Pair = N'GpMmcf';

            -- arm NULL vs Mako 0 on a single-value label: the L23-3 fabricated zero (until H4).
            UPDATE #Diff
                SET DayBlock = 'L23-3'
                WHERE Pair = N'GpMmcf'
                  AND ArmNum IS NULL
                  AND MakoNum = 0;

            -- A (as-of, column) block is VERSION when any of its cells differs by more than one
            -- unit at its label's scale (1 MMcf, 0.1 TJ), or is missing on one side.
            UPDATE x
                SET x.DayBlock = CASE
                                     WHEN EXISTS (
                                              SELECT 1
                                                  FROM #Diff AS y
                                                  WHERE y.Pair = N'GpMmcf'
                                                    AND y.KeyDate = x.KeyDate
                                                    AND y.ColumnName = x.ColumnName
                                                    AND ISNULL(y.DayBlock, '') <> 'L23-3'
                                                    AND (   y.ArmNum IS NULL
                                                         OR y.MakoNum IS NULL
                                                         OR ABS(y.ArmNum - y.MakoNum) > CASE WHEN y.Scale = 1 THEN 0.100001 ELSE 1.000001 END)
                                          ) THEN 'VERSION'
                                     ELSE 'ROUNDING'
                                 END
                FROM #Diff AS x
                WHERE x.Pair = N'GpMmcf'
                  AND x.DayBlock IS NULL;

            DECLARE @GtMissArm   BIGINT = ISNULL(@GpMissArm, 0),
                    @GtMissMako  BIGINT = ISNULL(@GpMissMako, 0),
                    @GtShadow    INT,
                    @GtDays      INT,
                    @GtCells     INT,
                    @GtRounding  INT,
                    @GtTj        INT,
                    @GtSign      INT,
                    @GtL233      INT,
                    @GtVerDays   INT;

            SELECT @GtShadow = COUNT(*)
                FROM #Diff
                WHERE Pair = N'GpMmcf'
                  AND DayBlock <> 'L23-3'
                  AND @ShadowFrom IS NOT NULL
                  AND KeyDate >= @ShadowFrom;

            SELECT @GtDays = COUNT(DISTINCT KeyDate),
                   @GtCells = COUNT(*),
                   @GtRounding = SUM(CASE WHEN DayBlock = 'ROUNDING' THEN 1 ELSE 0 END),
                   @GtTj = SUM(CASE WHEN DayBlock = 'ROUNDING' AND Scale = 1 THEN 1 ELSE 0 END)
                FROM #Diff
                WHERE Pair = N'GpMmcf'
                  AND DayBlock <> 'L23-3'
                  AND (@ShadowFrom IS NULL OR KeyDate < @ShadowFrom);

            SELECT @GtSign = COUNT(*)
                FROM #Diff
                WHERE Pair = N'GpMmcf'
                  AND KeyDate <= '2021-11-15'
                  AND ArmNum * MakoNum < 0;

            SELECT @GtL233 = COUNT(*)
                FROM #Diff
                WHERE Pair = N'GpMmcf'
                  AND DayBlock = 'L23-3';

            SELECT @GtVerDays = COUNT(DISTINCT KeyDate)
                FROM #Diff
                WHERE Pair = N'GpMmcf'
                  AND DayBlock = 'VERSION';

            INSERT INTO #Result (TablePair, Issue, KeyValues, ColumnName, ArmValue, MakoValue)
                VALUES (N'GpMmcf', 'GATE', N'G-T1 1 labels: every Mako label has a derived row (MISSING_IN_ARM)',
                        CASE WHEN @GtMissArm = 0 THEN N'PASS' ELSE N'FAIL' END,
                        CONCAT(@GtMissArm, N' missing in arm'), N'0'),
                       (N'GpMmcf', 'GATE', N'G-T1 1 labels: MISSING_IN_MAKO (only as-of 2023-06-02 and dates the legacy has not written)',
                        N'INFO',
                        CONCAT(@GtMissMako, N' missing in Mako'), N'review the MISSING_IN_MAKO rows'),
                       (N'GpMmcf', 'GATE', N'G-T1 2 shadow days exact (cells differing on or after @ShadowFrom)',
                        CASE
                            WHEN @ShadowFrom IS NULL THEN N'INFO'
                            WHEN @GtShadow = 0 THEN N'PASS'
                            ELSE N'FAIL'
                        END,
                        CASE
                            WHEN @ShadowFrom IS NULL THEN N'pass @ShadowFrom to evaluate'
                            ELSE CONCAT(@GtShadow, N' cell(s) from ', CONVERT(CHAR(10), @ShadowFrom, 23))
                        END,
                        N'0'),
                       (N'GpMmcf', 'GATE', N'G-T1 3 history residue no worse than the 13a baseline (days / cells / ROUNDING cells)',
                        CASE
                            WHEN ISNULL(@GtDays, 0) <= 75 AND ISNULL(@GtCells, 0) <= 304 AND ISNULL(@GtRounding, 0) <= 17 THEN N'PASS'
                            ELSE N'FAIL'
                        END,
                        CONCAT(ISNULL(@GtDays, 0), N' / ', ISNULL(@GtCells, 0), N' / ', ISNULL(@GtRounding, 0)),
                        N'<= 75 / <= 304 / <= 17'),
                       (N'GpMmcf', 'GATE', N'G-T1 4 SD/OBA (TJ) cells differing outside VERSION blocks',
                        CASE WHEN ISNULL(@GtTj, 0) = 0 THEN N'PASS' ELSE N'FAIL' END,
                        CONCAT(ISNULL(@GtTj, 0), N' cell(s)'), N'0'),
                       (N'GpMmcf', 'GATE', N'G-T1 5 old era (as-of <= 2021-11-15): signs match the HTML',
                        CASE WHEN @GtSign = 0 THEN N'PASS' ELSE N'FAIL' END,
                        CONCAT(@GtSign, N' sign mismatch(es)'), N'0'),
                       (N'GpMmcf', 'GATE', N'G-T1 6 Total Export Deliveries (Gross) is out of scope (not derived, not in Mako, TC7)',
                        N'INFO', NULL, NULL),
                       (N'GpMmcf', 'GATE', N'G-T1 7 VERSION days the switch replaces (TC13 sign-off list: the VERSION_DAY rows)',
                        N'INFO', CONCAT(@GtVerDays, N' as-of date(s)'), N'owner signs off'),
                       (N'GpMmcf', 'GATE', N'L23-3 fabricated zeros still in Mako (arm NULL vs Mako 0; expected 0 after H4)',
                        N'INFO', CONCAT(@GtL233, N' cell(s)'), N'0 after H4');

            INSERT INTO #Result (TablePair, Issue, KeyValues, ColumnName, ArmValue, MakoValue, DayBlock)
                SELECT N'GpMmcf', 'VERSION_DAY', CONVERT(NVARCHAR(10), b.KeyDate, 23),
                       STRING_AGG(CAST(b.ColumnName AS NVARCHAR(MAX)), N', ') WITHIN GROUP (ORDER BY b.ColumnName),
                       CONCAT(SUM(b.Cells), N' cell(s)'), NULL, 'VERSION'
                    FROM (
                        SELECT d.KeyDate, d.ColumnName, COUNT(*) AS Cells
                            FROM #Diff AS d
                            WHERE d.Pair = N'GpMmcf'
                              AND d.DayBlock = 'VERSION'
                            GROUP BY d.KeyDate, d.ColumnName
                    ) AS b
                    GROUP BY b.KeyDate;
        END

    -- ---- VALUE_DIFF rows, capped per pair ---------------------------------------------------
    INSERT INTO #Result (TablePair, Issue, KeyValues, ColumnName, ArmValue, MakoValue, DayBlock)
        SELECT x.Pair, 'VALUE_DIFF', x.KeyValues, x.ColumnName, x.ArmValue, x.MakoValue, x.DayBlock
            FROM (
                SELECT d.Pair, d.KeyValues, d.ColumnName, d.ArmValue, d.MakoValue, d.DayBlock,
                       ROW_NUMBER() OVER (PARTITION BY d.Pair ORDER BY d.KeyDate, d.KeyValues, d.ColumnName) AS rn
                    FROM #Diff AS d
            ) AS x
            WHERE x.rn <= @MaxRowsPerIssue;

    SELECT r.TablePair, r.Issue, r.KeyValues, r.ColumnName, r.ArmValue, r.MakoValue, r.DayBlock
        FROM #Result AS r
        ORDER BY r.TablePair,
                 CASE r.Issue
                     WHEN 'SUMMARY' THEN 0
                     WHEN 'GATE' THEN 1
                     WHEN 'VERSION_DAY' THEN 2
                     ELSE 3
                 END,
                 r.Issue,
                 r.Seq;
END
GO
