USE [ERCOT];
GO

-- =====================================================================================
-- ERCOT 004 - arm.usp_CompareArmToMako (design P9, §8.7, §10 step 5 gates, step 9)
--
-- WHERE IT RUNS    ARMH-OPSDB01 / database ERCOT. The proc READS Mako; it never writes it.
--                  Every Mako reference is dynamic SQL, so creating the proc does not depend on
--                  Mako's shape, and a run adapts to it: before a hotfix appends a key column
--                  (PostedRepeatFlag EH3, fuel-mix DSTFlag EH1) the Mako side reads it as 0;
--                  before a hotfix appends a value column (PowerStorageCharging/Discharging
--                  EH1, SCED ReportDate EH5) that column is skipped and SUMMARY names it; a
--                  Mako table that does not exist yet (the two correction tables before EH1)
--                  gives one SUMMARY row and nothing else.
-- WHAT IT CHANGES  CREATE OR ALTER of arm.usp_CompareArmToMako. Nothing else.
-- ORDER (§10)      Step 2, after 003. Used daily in the shadow (step 5) and after the switch
--                  (step 9). Dropped later with the legacy objects (step 12).
-- RE-RUNNABLE      Yes. REVERT: DROP PROCEDURE arm.usp_CompareArmToMako.
--
-- R4: the arm side is the arm.vw_Mako_* views of 003 (or their windowed twins
-- arm.fn_Mako_<X>, the same columns, for the five pairs whose window column is a cast) -
-- exactly what the merges write. Thirteen pairs, one per Mako target (the eleven legacy
-- tables + the two new correction tables):
--   Pair                 arm side                          Mako table                                    window column
--   ActualSystemLoad     arm.vw_Mako_ActualSystemLoad      ercot.Actual_System_Load_by_Forecast_Zone     OperatingDay
--   LfStudyArea          arm.fn_Mako_LfStudyArea           ercot.LF_By_Model_Study_Area                  PostedDateTime
--   LfWeatherZone        arm.fn_Mako_LfWeatherZone         ercot.LF_By_Model_Weather_Zone                PostedDateTime
--   Wpp                  arm.fn_Mako_Wpp                   ercot.WPP_Hourly_Actual_Forecast_Geo          PostedDateTime
--   SppGeo               arm.fn_Mako_SppGeo                ercot.SPP_Hourly_Actual_Forecast_Geo          PostedDateTime
--   FuelMix              arm.vw_Mako_FuelMix               ercot.Fuel_Mix                                GenDateTime
--   DamSpp               arm.vw_Mako_DamSpp                vendor.ERCOT_DAM_Settlement_Point_Prices      DeliveryDate
--   DamHubZone           arm.vw_Mako_DamHubZone            vendor.ERCOT_DAM_Load_Zone_Hub_Prices         DeliveryDate
--   RtmHubZone           arm.vw_Mako_RtmHubZone            vendor.ERCOT_RTM_Load_Zone_Hub_Prices         DeliveryDate
--   PriceCorrection      arm.vw_Mako_PriceCorrection       vendor.ERCOT_Price_Corrections (new)          PriceCorrectionWall
--   ScedPriceCorrection  arm.vw_Mako_ScedPriceCorrection   vendor.ERCOT_SCED_Price_Corrections (new)     PriceCorrectionWall
--   Sced                 arm.fn_Mako_Sced                  vendor.ERCOT_LMPSROSNODENP                    SCEDTimestamp
--   DamLmp               arm.vw_Mako_DamLmp                vendor.ERCOT_DAM_Hourly_LMPs                  DeliveryDate
-- Keys and values are compared under the Mako column names, in the Mako types the views
-- already produce. Live arm rows only (IsDeleted = 0): a tombstoned arm key still in Mako is
-- MISSING_IN_ARM, which is what the merge's delete branch would remove.
--
-- Output: one result set in the shape of arm.usp_CompareArmToDbo -
--   (TablePair, Issue, KeyValues, ColumnName, ArmValue, MakoValue) - plus a trailing Class:
--   SUMMARY            per pair: window, Mako table, row counts and the uncapped issue counts
--   MISSING_IN_MAKO    an arm key absent from the Mako table (within the window)
--   MISSING_IN_ARM     a Mako key with no live arm row (within the window)
--   VALUE_DIFF         one row per differing column of a key-matched pair (numbers compared
--                      exactly as FLOAT in the Mako type; text BIN2)
--   DUPLICATE_IN_MAKO  a Mako key held more than once (Mako SCED and DAM LMP have no unique
--                      key before EH5/EH4; the §13a census found none; any new one is listed
--                      for the hotfix)
-- Classes (column Class):
--   REAL_ROUNDING      VALUE_DIFF on a price whose two sides are equal once rounded to 2 dp:
--                      single-precision residue, invisible in the ER3 views
--   FALLBACK_POSTING   forecasts: a key whose posting lies in a fall-back day's 01:00-01:59
--                      (E2: arm holds both postings, the legacy one ambiguous one)
--   LEGACY_GAP         MISSING_IN_MAKO where Mako holds NOTHING for the key's whole group (the
--                      operating/delivery day, the posting, the SCED run, the fuel-mix day):
--                      a day the legacy never loaded, which the merge will fill (E3)
--   DUPLICATE_IN_MAKO  on DUPLICATE_IN_MAKO rows
--
-- Parameters
--   @Date / @DateTo  window on the pair's window column, by Central calendar day (both
--                    inclusive). @Date alone = one day. Both NULL = the arm table's own
--                    MIN..MAX - not allowed for DamLmp and Sced (a full compare of 250M /
--                    160M rows is not a shadow check): with @TablePair NULL they are skipped
--                    with a SUMMARY note, and asked for by name they THROW.
--   @TablePair       one of the 13 names above; NULL = all.
--   @MaxRowsPerIssue cap on listed rows per issue and pair (counts stay exact).
--   @MaxNodeDays     the largest window allowed for DamLmp and Sced (7 days, ~3.3M / ~2.4M
--                    rows a side in tempdb). It applies whenever either pair is in the run,
--                    INCLUDING @TablePair NULL: a longer @Date..@DateTo THROWs up front, so a
--                    long all-pairs window must instead name the pairs it wants one by one.
-- ⚠ Cost. Each pair copies its window from both sides into tempdb once, then compares there.
--   Before EH5, Mako SCED has no index on SCEDTimestamp, so every Sced call scans its 160M rows;
--   after EH5 it is a clustered range read. Forecast pairs over the full arm range copy tens of
--   millions of rows: pass @Date for the daily gate.
-- =====================================================================================

CREATE OR ALTER PROCEDURE arm.usp_CompareArmToMako
    @Date            DATE    = NULL,
    @DateTo          DATE    = NULL,
    @TablePair       SYSNAME = NULL,
    @MaxRowsPerIssue INT     = 1000,
    @MaxNodeDays     INT     = 7
AS
BEGIN
    SET NOCOUNT ON;

    DECLARE @sql           NVARCHAR(MAX),
            @Ord           INT,
            @Pair          SYSNAME,
            @ArmSource     NVARCHAR(400),
            @MakoTable     NVARCHAR(256),
            @DateCol       SYSNAME,
            @DateType      NVARCHAR(30),
            @ArmBase       NVARCHAR(256),
            @ArmMinExpr    NVARCHAR(200),
            @ArmMaxExpr    NVARCHAR(200),
            @GroupJoin     NVARCHAR(600),
            @IsForecast    BIT,
            @RequiresDate  BIT,
            @lo            DATE,
            @hi            DATE,
            @KeyListA      NVARCHAR(MAX),
            @KeyListM      NVARCHAR(MAX),
            @KeyCols       NVARCHAR(MAX),
            @KeyColsD      NVARCHAR(MAX),
            @KeyJoin       NVARCHAR(MAX),
            @KeyExprA      NVARCHAR(MAX),
            @KeyExprD      NVARCHAR(MAX),
            @ValListA      NVARCHAR(MAX),
            @ValListM      NVARCHAR(MAX),
            @ValuesClause  NVARCHAR(MAX),
            @FallbackA     NVARCHAR(400),
            @FallbackD     NVARCHAR(400),
            @ClassMissMako NVARCHAR(MAX),
            @ClassMissArm  NVARCHAR(MAX),
            @ClassDiff     NVARCHAR(MAX),
            @MissingKeys   NVARCHAR(400),
            @SkippedVals   NVARCHAR(400),
            @AbsentKeys    NVARCHAR(400),
            @ArmRows       BIGINT,
            @MakoRows      BIGINT,
            @Dups          BIGINT,
            @MissMako      BIGINT,
            @MissMakoGap   BIGINT,
            @MissMakoFb    BIGINT,
            @MissArm       BIGINT,
            @MissArmFb     BIGINT,
            @Diffs         BIGINT,
            @DiffsReal     BIGINT,
            @DiffsFb       BIGINT;

    IF (@TablePair IS NOT NULL
        AND @TablePair NOT IN (N'ActualSystemLoad', N'LfStudyArea', N'LfWeatherZone', N'Wpp', N'SppGeo', N'FuelMix', N'DamSpp',
                               N'DamHubZone', N'RtmHubZone', N'PriceCorrection', N'ScedPriceCorrection', N'Sced', N'DamLmp'))
        BEGIN
            THROW 51610, N'arm.usp_CompareArmToMako: @TablePair must be ActualSystemLoad, LfStudyArea, LfWeatherZone, Wpp, SppGeo, FuelMix, DamSpp, DamHubZone, RtmHubZone, PriceCorrection, ScedPriceCorrection, Sced, DamLmp or NULL.', 1;
        END

    IF (@Date IS NULL AND @DateTo IS NOT NULL)
        BEGIN
            THROW 51610, N'arm.usp_CompareArmToMako: @DateTo needs @Date.', 1;
        END

    IF (@DateTo < @Date)
        BEGIN
            THROW 51610, N'arm.usp_CompareArmToMako: @DateTo is before @Date.', 1;
        END

    IF (@MaxRowsPerIssue IS NULL OR @MaxRowsPerIssue < 1)
        BEGIN
            SET @MaxRowsPerIssue = 1000;
        END

    IF (@MaxNodeDays IS NULL OR @MaxNodeDays < 1)
        BEGIN
            SET @MaxNodeDays = 7;
        END

    IF (@TablePair IN (N'DamLmp', N'Sced') AND @Date IS NULL)
        BEGIN
            THROW 51610, N'arm.usp_CompareArmToMako: @Date is required for DamLmp and Sced (a full compare of 250M / 160M rows is not a shadow check).', 1;
        END

    -- The @MaxNodeDays cap holds whenever DamLmp or Sced is IN the run: named, or included by
    -- @TablePair NULL. Each side of a pair is copied into tempdb, so an all-pairs call with a
    -- long window would otherwise copy ~250M + ~160M rows a side. No exception: the caller
    -- narrows the window or names another pair. (@Date NULL with @TablePair NULL compares no
    -- node rows: both pairs are skipped with a SUMMARY note in the loop.)
    IF ((@TablePair IS NULL OR @TablePair IN (N'DamLmp', N'Sced'))
        AND @Date IS NOT NULL
        AND DATEDIFF(DAY, @Date, ISNULL(@DateTo, @Date)) + 1 > @MaxNodeDays)
        BEGIN
            THROW 51610, N'arm.usp_CompareArmToMako: the window is longer than @MaxNodeDays and includes DamLmp / Sced (named, or by @TablePair NULL); compare those two in parts of at most @MaxNodeDays days, or name another pair for the long window.', 1;
        END

    IF (DB_ID(N'Mako') IS NULL)
        BEGIN
            THROW 51610, N'arm.usp_CompareArmToMako: there is no Mako database on this server.', 1;
        END

    -- ---- pairs --------------------------------------------------------------------------------
    DECLARE @Pairs TABLE
    (
        Ord          INT           NOT NULL PRIMARY KEY,
        Pair         SYSNAME       NOT NULL,
        ArmSource    NVARCHAR(400) NOT NULL,   -- @loW/@hiW are bound by the dynamic batch
        MakoTable    NVARCHAR(256) NOT NULL,
        DateCol      SYSNAME       NOT NULL,
        DateType     NVARCHAR(30)  NOT NULL,
        ArmBase      NVARCHAR(256) NOT NULL,   -- for the default window (@Date NULL)
        ArmMinExpr   NVARCHAR(200) NOT NULL,
        ArmMaxExpr   NVARCHAR(200) NOT NULL,
        GroupJoin    NVARCHAR(600) NOT NULL,   -- LEGACY_GAP: g = Mako, a = arm; '' = no class
        IsForecast   BIT           NOT NULL,   -- FALLBACK_POSTING on PostedDateTime
        RequiresDate BIT           NOT NULL
    );

    INSERT INTO @Pairs (Ord, Pair, ArmSource, MakoTable, DateCol, DateType, ArmBase, ArmMinExpr, ArmMaxExpr, GroupJoin, IsForecast, RequiresDate)
        VALUES
            (1, N'ActualSystemLoad', N'arm.vw_Mako_ActualSystemLoad', N'Mako.ercot.Actual_System_Load_by_Forecast_Zone',
             N'OperatingDay', N'DATE', N'arm.ActualSystemLoad', N'MIN(b.OperatingDay)', N'MAX(b.OperatingDay)',
             N'g.OperatingDay = a.OperatingDay', 0, 0),
            (2, N'LfStudyArea', N'arm.fn_Mako_LfStudyArea(@loW, @hiW)', N'Mako.ercot.LF_By_Model_Study_Area',
             N'PostedDateTime', N'SMALLDATETIME', N'arm.LoadForecastStudyArea', N'CONVERT(DATE, MIN(b.PostedWall))', N'CONVERT(DATE, MAX(b.PostedWall))',
             N'g.PostedDateTime = a.PostedDateTime', 1, 0),
            (3, N'LfWeatherZone', N'arm.fn_Mako_LfWeatherZone(@loW, @hiW)', N'Mako.ercot.LF_By_Model_Weather_Zone',
             N'PostedDateTime', N'SMALLDATETIME', N'arm.LoadForecastWeatherZone', N'CONVERT(DATE, MIN(b.PostedWall))', N'CONVERT(DATE, MAX(b.PostedWall))',
             N'g.PostedDateTime = a.PostedDateTime', 1, 0),
            (4, N'Wpp', N'arm.fn_Mako_Wpp(@loW, @hiW)', N'Mako.ercot.WPP_Hourly_Actual_Forecast_Geo',
             N'PostedDateTime', N'DATETIME', N'arm.WindPowerForecast', N'CONVERT(DATE, MIN(b.PostedWall))', N'CONVERT(DATE, MAX(b.PostedWall))',
             N'g.PostedDateTime = a.PostedDateTime', 1, 0),
            (5, N'SppGeo', N'arm.fn_Mako_SppGeo(@loW, @hiW)', N'Mako.ercot.SPP_Hourly_Actual_Forecast_Geo',
             N'PostedDateTime', N'DATETIME', N'arm.SolarPowerForecast', N'CONVERT(DATE, MIN(b.PostedWall))', N'CONVERT(DATE, MAX(b.PostedWall))',
             N'g.PostedDateTime = a.PostedDateTime', 1, 0),
            (6, N'FuelMix', N'arm.vw_Mako_FuelMix', N'Mako.ercot.Fuel_Mix',
             N'GenDateTime', N'SMALLDATETIME', N'arm.FuelMix', N'CONVERT(DATE, MIN(b.GenDateTime))', N'CONVERT(DATE, MAX(b.GenDateTime))',
             N'g.GenDateTime >= CONVERT(SMALLDATETIME, CONVERT(DATE, a.GenDateTime)) AND g.GenDateTime < CONVERT(SMALLDATETIME, DATEADD(DAY, 1, CONVERT(DATE, a.GenDateTime)))', 0, 0),
            (7, N'DamSpp', N'arm.vw_Mako_DamSpp', N'Mako.vendor.ERCOT_DAM_Settlement_Point_Prices',
             N'DeliveryDate', N'DATE', N'arm.DamSettlementPointPrice', N'MIN(b.DeliveryDate)', N'MAX(b.DeliveryDate)',
             N'g.DeliveryDate = a.DeliveryDate', 0, 0),
            (8, N'DamHubZone', N'arm.vw_Mako_DamHubZone', N'Mako.vendor.ERCOT_DAM_Load_Zone_Hub_Prices',
             N'DeliveryDate', N'DATE', N'arm.DamHubZonePrice', N'MIN(b.DeliveryDate)', N'MAX(b.DeliveryDate)',
             N'g.DeliveryDate = a.DeliveryDate', 0, 0),
            (9, N'RtmHubZone', N'arm.vw_Mako_RtmHubZone', N'Mako.vendor.ERCOT_RTM_Load_Zone_Hub_Prices',
             N'DeliveryDate', N'DATE', N'arm.RtmHubZonePrice', N'MIN(b.DeliveryDate)', N'MAX(b.DeliveryDate)',
             N'g.DeliveryDate = a.DeliveryDate', 0, 0),
            (10, N'PriceCorrection', N'arm.vw_Mako_PriceCorrection', N'Mako.vendor.ERCOT_Price_Corrections',
             N'PriceCorrectionWall', N'DATETIME2(0)', N'arm.PriceCorrection', N'CONVERT(DATE, MIN(b.PriceCorrectionWall))', N'CONVERT(DATE, MAX(b.PriceCorrectionWall))',
             N'', 0, 0),
            (11, N'ScedPriceCorrection', N'arm.vw_Mako_ScedPriceCorrection', N'Mako.vendor.ERCOT_SCED_Price_Corrections',
             N'PriceCorrectionWall', N'DATETIME2(0)', N'arm.ScedPriceCorrection', N'CONVERT(DATE, MIN(b.PriceCorrectionWall))', N'CONVERT(DATE, MAX(b.PriceCorrectionWall))',
             N'', 0, 0),
            (12, N'Sced', N'arm.fn_Mako_Sced(@loW, @hiW)', N'Mako.vendor.ERCOT_LMPSROSNODENP',
             N'SCEDTimestamp', N'DATETIME', N'arm.ScedLmp', N'CONVERT(DATE, MIN(b.ScedTimestamp))', N'CONVERT(DATE, MAX(b.ScedTimestamp))',
             N'g.SCEDTimestamp = a.SCEDTimestamp AND g.RepeatedHourFlag = a.RepeatedHourFlag', 0, 1),
            (13, N'DamLmp', N'arm.vw_Mako_DamLmp', N'Mako.vendor.ERCOT_DAM_Hourly_LMPs',
             N'DeliveryDate', N'DATE', N'arm.DamHourlyLmp', N'MIN(b.DeliveryDate)', N'MAX(b.DeliveryDate)',
             N'g.DeliveryDate = a.DeliveryDate', 0, 1);

    IF (@TablePair IS NOT NULL)
        BEGIN
            DELETE FROM @Pairs
                WHERE Pair <> @TablePair;
        END

    -- ---- keys: Mako column name, display format, the Mako-side stand-in while a hotfix has not
    -- appended the column yet (NULL = the column must exist) --------------------------------------
    -- Fmt: D = date (style 23), T = date/time (style 120), '' = plain.
    DECLARE @Keys TABLE
    (
        Pair       SYSNAME       NOT NULL,
        Ord        INT           NOT NULL,
        Col        SYSNAME       NOT NULL,
        Fmt        CHAR(1)       NOT NULL,
        AbsentExpr NVARCHAR(100) NULL,
        PRIMARY KEY (Pair, Ord)
    );

    INSERT INTO @Keys (Pair, Ord, Col, Fmt, AbsentExpr)
        VALUES (N'ActualSystemLoad',    1, N'OperatingDay',        'D', NULL),
               (N'ActualSystemLoad',    2, N'HourEnding',          '',  NULL),
               (N'ActualSystemLoad',    3, N'DSTFlag',             '',  NULL),
               (N'LfStudyArea',         1, N'PostedDateTime',      'T', NULL),
               (N'LfStudyArea',         2, N'PostedRepeatFlag',    '',  N'CAST(0 AS BIT)'),
               (N'LfStudyArea',         3, N'DeliveryDate',        'D', NULL),
               (N'LfStudyArea',         4, N'HourEnding',          '',  NULL),
               (N'LfStudyArea',         5, N'Model',               '',  NULL),
               (N'LfStudyArea',         6, N'DSTFlag',             '',  NULL),
               (N'LfWeatherZone',       1, N'PostedDateTime',      'T', NULL),
               (N'LfWeatherZone',       2, N'PostedRepeatFlag',    '',  N'CAST(0 AS BIT)'),
               (N'LfWeatherZone',       3, N'DeliveryDate',        'D', NULL),
               (N'LfWeatherZone',       4, N'HourEnding',          '',  NULL),
               (N'LfWeatherZone',       5, N'Model',               '',  NULL),
               (N'LfWeatherZone',       6, N'DSTFlag',             '',  NULL),
               (N'Wpp',                 1, N'PostedDateTime',      'T', NULL),
               (N'Wpp',                 2, N'PostedRepeatFlag',    '',  N'CAST(0 AS BIT)'),
               (N'Wpp',                 3, N'DeliveryDate',        'D', NULL),
               (N'Wpp',                 4, N'HourEnding',          '',  NULL),
               (N'Wpp',                 5, N'DSTFlag',             '',  NULL),
               (N'SppGeo',              1, N'PostedDateTime',      'T', NULL),
               (N'SppGeo',              2, N'PostedRepeatFlag',    '',  N'CAST(0 AS BIT)'),
               (N'SppGeo',              3, N'DeliveryDate',        'D', NULL),
               (N'SppGeo',              4, N'HourEnding',          '',  NULL),
               (N'SppGeo',              5, N'DSTFlag',             '',  NULL),
               (N'FuelMix',             1, N'GenDateTime',         'T', NULL),
               (N'FuelMix',             2, N'DSTFlag',             '',  N'CAST(0 AS BIT)'),
               (N'DamSpp',              1, N'DeliveryDate',        'D', NULL),
               (N'DamSpp',              2, N'HourEnding',          '',  NULL),
               (N'DamSpp',              3, N'SettlementPoint',     '',  NULL),
               (N'DamSpp',              4, N'DSTFlag',             '',  NULL),
               (N'DamHubZone',          1, N'DeliveryDate',        'D', NULL),
               (N'DamHubZone',          2, N'HourEnding',          '',  NULL),
               (N'DamHubZone',          3, N'RepeatedHourFlag',    '',  NULL),
               (N'DamHubZone',          4, N'SettlementPoint',     '',  NULL),
               (N'RtmHubZone',          1, N'DeliveryDate',        'D', NULL),
               (N'RtmHubZone',          2, N'DeliveryHour',        '',  NULL),
               (N'RtmHubZone',          3, N'DeliveryInterval',    '',  NULL),
               (N'RtmHubZone',          4, N'RepeatedHourFlag',    '',  NULL),
               (N'RtmHubZone',          5, N'SettlementPointName', '',  NULL),
               (N'RtmHubZone',          6, N'SettlementPointType', '',  NULL),
               (N'PriceCorrection',     1, N'Endpoint',            '',  NULL),
               (N'PriceCorrection',     2, N'DeliveryDate',        'D', NULL),
               (N'PriceCorrection',     3, N'DeliveryHour',        '',  NULL),
               (N'PriceCorrection',     4, N'DeliveryInterval',    '',  NULL),
               (N'PriceCorrection',     5, N'DSTFlag',             '',  NULL),
               (N'PriceCorrection',     6, N'PointName',           '',  NULL),
               (N'PriceCorrection',     7, N'PointType',           '',  NULL),
               (N'PriceCorrection',     8, N'PriceCorrectionWall', 'T', NULL),
               (N'ScedPriceCorrection', 1, N'ScedTimestamp',       'T', NULL),
               (N'ScedPriceCorrection', 2, N'RepeatHourFlag',      '',  NULL),
               (N'ScedPriceCorrection', 3, N'SettlementPoint',     '',  NULL),
               (N'ScedPriceCorrection', 4, N'PriceCorrectionWall', 'T', NULL),
               (N'Sced',                1, N'SCEDTimestamp',       'T', NULL),
               (N'Sced',                2, N'RepeatedHourFlag',    '',  NULL),
               (N'Sced',                3, N'SettlementPoint',     '',  NULL),
               (N'DamLmp',              1, N'DeliveryDate',        'D', NULL),
               (N'DamLmp',              2, N'HourEnding',          '',  NULL),
               (N'DamLmp',              3, N'BusName',             '',  NULL),
               (N'DamLmp',              4, N'DSTFlag',             '',  NULL);

    -- ---- value columns. Kind: N = number (FLOAT, exact), P = price (FLOAT, exact; equal at
    -- 2 dp = REAL_ROUNDING), T = text (BIN2), O = other (bit, date/time). Optional = 1: skipped
    -- while the Mako table lacks it (a hotfix appends it) -----------------------------------------
    DECLARE @Vals TABLE
    (
        Pair     SYSNAME NOT NULL,
        Ord      INT     NOT NULL,
        Col      SYSNAME NOT NULL,
        Kind     CHAR(1) NOT NULL,
        Optional BIT     NOT NULL,
        PRIMARY KEY (Pair, Ord)
    );

    INSERT INTO @Vals (Pair, Ord, Col, Kind, Optional)
        VALUES (N'ActualSystemLoad',    1, N'North',                   'N', 0),
               (N'ActualSystemLoad',    2, N'South',                   'N', 0),
               (N'ActualSystemLoad',    3, N'West',                    'N', 0),
               (N'ActualSystemLoad',    4, N'Houston',                 'N', 0),
               (N'ActualSystemLoad',    5, N'Total',                   'N', 0),
               (N'LfStudyArea',         1, N'Valley',                  'N', 0),
               (N'LfWeatherZone',       1, N'Coast',                   'N', 0),
               (N'LfWeatherZone',       2, N'East',                    'N', 0),
               (N'LfWeatherZone',       3, N'FarWest',                 'N', 0),
               (N'LfWeatherZone',       4, N'North',                   'N', 0),
               (N'LfWeatherZone',       5, N'NorthCentral',            'N', 0),
               (N'LfWeatherZone',       6, N'SouthCentral',            'N', 0),
               (N'LfWeatherZone',       7, N'Southern',                'N', 0),
               (N'LfWeatherZone',       8, N'West',                    'N', 0),
               (N'LfWeatherZone',       9, N'SystemTotal',             'N', 0),
               (N'LfWeatherZone',      10, N'InUseFlag',               'O', 0),
               (N'Wpp',                 1, N'GenSystemWide',           'N', 0),
               (N'Wpp',                 2, N'COPHSLSystemWide',        'N', 0),
               (N'Wpp',                 3, N'STWPFSystemWide',         'N', 0),
               (N'Wpp',                 4, N'WGRPPSystemWide',         'N', 0),
               (N'Wpp',                 5, N'GenPanhandle',            'N', 0),
               (N'Wpp',                 6, N'COPHSLPanhandle',         'N', 0),
               (N'Wpp',                 7, N'STWPFPanhandle',          'N', 0),
               (N'Wpp',                 8, N'WGRPPPanhandle',          'N', 0),
               (N'Wpp',                 9, N'GenCoastal',              'N', 0),
               (N'Wpp',                10, N'COPHSLCoastal',           'N', 0),
               (N'Wpp',                11, N'STWPFCoastal',            'N', 0),
               (N'Wpp',                12, N'WGRPPCoastal',            'N', 0),
               (N'Wpp',                13, N'GenSouth',                'N', 0),
               (N'Wpp',                14, N'COPHSLSouth',             'N', 0),
               (N'Wpp',                15, N'STWPFSouth',              'N', 0),
               (N'Wpp',                16, N'WGRPPSouth',              'N', 0),
               (N'Wpp',                17, N'GenWest',                 'N', 0),
               (N'Wpp',                18, N'COPHSLWest',              'N', 0),
               (N'Wpp',                19, N'STWPFWest',               'N', 0),
               (N'Wpp',                20, N'WGRPPWest',               'N', 0),
               (N'Wpp',                21, N'GenNorth',                'N', 0),
               (N'Wpp',                22, N'COPHSLNorth',             'N', 0),
               (N'Wpp',                23, N'STWPFNorth',              'N', 0),
               (N'Wpp',                24, N'WGRPPNorth',              'N', 0),
               (N'Wpp',                25, N'HSLSystemWide',           'N', 0),
               (N'SppGeo',              1, N'GenSystemWide',           'N', 0),
               (N'SppGeo',              2, N'COPHSLSystemWide',        'N', 0),
               (N'SppGeo',              3, N'STPPFSystemWide',         'N', 0),
               (N'SppGeo',              4, N'PVGRPPSystemWide',        'N', 0),
               (N'SppGeo',              5, N'GenCenterWest',           'N', 0),
               (N'SppGeo',              6, N'COPHSLCenterWest',        'N', 0),
               (N'SppGeo',              7, N'STPPFCenterWest',         'N', 0),
               (N'SppGeo',              8, N'PVGRPPCenterWest',        'N', 0),
               (N'SppGeo',              9, N'GenNorthWest',            'N', 0),
               (N'SppGeo',             10, N'COPHSLNorthWest',         'N', 0),
               (N'SppGeo',             11, N'STPPFNorthWest',          'N', 0),
               (N'SppGeo',             12, N'PVGRPPNorthWest',         'N', 0),
               (N'SppGeo',             13, N'GenFarWest',              'N', 0),
               (N'SppGeo',             14, N'COPHSLFarWest',           'N', 0),
               (N'SppGeo',             15, N'STPPFFarWest',            'N', 0),
               (N'SppGeo',             16, N'PVGRPPFarWest',           'N', 0),
               (N'SppGeo',             17, N'GenFarEast',              'N', 0),
               (N'SppGeo',             18, N'COPHSLFarEast',           'N', 0),
               (N'SppGeo',             19, N'STPPFFarEast',            'N', 0),
               (N'SppGeo',             20, N'PVGRPPFarEast',           'N', 0),
               (N'SppGeo',             21, N'GenSouthEast',            'N', 0),
               (N'SppGeo',             22, N'COPHSLSouthEast',         'N', 0),
               (N'SppGeo',             23, N'STPPFSouthEast',          'N', 0),
               (N'SppGeo',             24, N'PVGRPPSouthEast',         'N', 0),
               (N'SppGeo',             25, N'GenCenterEast',           'N', 0),
               (N'SppGeo',             26, N'COPHSLCenterEast',        'N', 0),
               (N'SppGeo',             27, N'STPPFCenterEast',         'N', 0),
               (N'SppGeo',             28, N'PVGRPPCenterEast',        'N', 0),
               (N'SppGeo',             29, N'HSLSystemWide',           'N', 0),
               (N'FuelMix',             1, N'CoalAndLignite',          'N', 0),
               (N'FuelMix',             2, N'Hydro',                   'N', 0),
               (N'FuelMix',             3, N'NaturalGas',              'N', 0),
               (N'FuelMix',             4, N'Nuclear',                 'N', 0),
               (N'FuelMix',             5, N'Other',                   'N', 0),
               (N'FuelMix',             6, N'PowerStorage',            'N', 0),
               (N'FuelMix',             7, N'Solar',                   'N', 0),
               (N'FuelMix',             8, N'Wind',                    'N', 0),
               (N'FuelMix',             9, N'PowerStorageCharging',    'N', 1),
               (N'FuelMix',            10, N'PowerStorageDischarging', 'N', 1),
               (N'DamSpp',              1, N'SettlementPointPrice',    'P', 0),
               (N'DamHubZone',          1, N'SettlementPointPrice',    'P', 0),
               (N'RtmHubZone',          1, N'SettlementPointPrice',    'P', 0),
               (N'PriceCorrection',     1, N'PriceOriginal',           'P', 0),
               (N'PriceCorrection',     2, N'PriceCorrected',          'P', 0),
               (N'PriceCorrection',     3, N'PriceCorrectionAt',       'O', 0),
               (N'ScedPriceCorrection', 1, N'LmpOriginal',             'P', 0),
               (N'ScedPriceCorrection', 2, N'LmpCorrected',            'P', 0),
               (N'ScedPriceCorrection', 3, N'PriceCorrectionAt',       'O', 0),
               (N'Sced',                1, N'LMP',                     'P', 0),
               (N'Sced',                2, N'ReportDate',              'T', 1),
               (N'DamLmp',              1, N'LMP',                     'P', 0);

    DECLARE @MakoCols TABLE (ColName SYSNAME NOT NULL PRIMARY KEY);

    CREATE TABLE #Result
    (
        Seq        INT            IDENTITY(1, 1) NOT NULL,
        TablePair  NVARCHAR(128)  COLLATE DATABASE_DEFAULT NOT NULL,
        Issue      VARCHAR(20)    NOT NULL,
        KeyValues  NVARCHAR(1000) COLLATE DATABASE_DEFAULT NULL,
        ColumnName NVARCHAR(256)  COLLATE DATABASE_DEFAULT NULL,
        ArmValue   NVARCHAR(1000) COLLATE DATABASE_DEFAULT NULL,
        MakoValue  NVARCHAR(1000) COLLATE DATABASE_DEFAULT NULL,
        Class      VARCHAR(20)    NULL
    );

    DECLARE pair_cur CURSOR LOCAL FAST_FORWARD FOR
        SELECT p.Ord, p.Pair, p.ArmSource, p.MakoTable, p.DateCol, p.DateType, p.ArmBase, p.ArmMinExpr, p.ArmMaxExpr,
               p.GroupJoin, p.IsForecast, p.RequiresDate
            FROM @Pairs AS p
            ORDER BY p.Ord;

    OPEN pair_cur;

    FETCH NEXT FROM pair_cur
        INTO @Ord, @Pair, @ArmSource, @MakoTable, @DateCol, @DateType, @ArmBase, @ArmMinExpr, @ArmMaxExpr, @GroupJoin, @IsForecast, @RequiresDate;

    WHILE (@@FETCH_STATUS = 0)
        BEGIN
            -- ---- the Mako table and its columns ------------------------------------------------
            DELETE FROM @MakoCols;

            INSERT INTO @MakoCols (ColName)
                EXEC sys.sp_executesql
                    N'SELECT c.name
                          FROM Mako.sys.columns AS c
                          WHERE c.object_id = OBJECT_ID(@t);',
                    N'@t NVARCHAR(256)',
                    @t = @MakoTable;

            SELECT @MissingKeys = STRING_AGG(CAST(k.Col AS NVARCHAR(MAX)), N', ')
                FROM @Keys AS k
                WHERE k.Pair = @Pair
                  AND k.AbsentExpr IS NULL
                  AND NOT EXISTS (
                        SELECT 1
                            FROM @MakoCols AS m
                            WHERE m.ColName = k.Col
                      );

            SELECT @SkippedVals = STRING_AGG(CAST(v.Col AS NVARCHAR(MAX)), N', ')
                FROM @Vals AS v
                WHERE v.Pair = @Pair
                  AND NOT EXISTS (
                        SELECT 1
                            FROM @MakoCols AS m
                            WHERE m.ColName = v.Col
                      );

            -- ---- window ------------------------------------------------------------------------
            SET @lo = @Date;
            SET @hi = ISNULL(@DateTo, @Date);

            IF (NOT EXISTS (
                    SELECT 1
                        FROM @MakoCols
                ))
                BEGIN
                    INSERT INTO #Result (TablePair, Issue, KeyValues, ColumnName, ArmValue, MakoValue)
                        VALUES (@Pair, 'SUMMARY', N'(nothing compared: the Mako table does not exist yet - its hotfix has not run)', @MakoTable, NULL, NULL);
                END
            ELSE IF (@MissingKeys IS NOT NULL
                     OR EXISTS (
                            SELECT 1
                                FROM @Vals AS v
                                WHERE v.Pair = @Pair
                                  AND v.Optional = 0
                                  AND NOT EXISTS (
                                        SELECT 1
                                            FROM @MakoCols AS m
                                            WHERE m.ColName = v.Col
                                      )
                        ))
                BEGIN
                    INSERT INTO #Result (TablePair, Issue, KeyValues, ColumnName, ArmValue, MakoValue)
                        VALUES (@Pair, 'SUMMARY', N'(nothing compared: the Mako table lacks a required column)', @MakoTable, NULL,
                                LEFT(CONCAT(N'missing: ', ISNULL(@MissingKeys, N''), N' ', ISNULL(@SkippedVals, N'')), 1000));
                END
            ELSE IF (@lo IS NULL AND @RequiresDate = 1)
                BEGIN
                    INSERT INTO #Result (TablePair, Issue, KeyValues, ColumnName, ArmValue, MakoValue)
                        VALUES (@Pair, 'SUMMARY', N'(skipped: @Date is required for this pair)', @MakoTable, NULL, NULL);
                END
            ELSE
                BEGIN
                    IF (@lo IS NULL)
                        BEGIN
                            SET @sql = N'SELECT @outLo = ' + @ArmMinExpr + N',
       @outHi = ' + @ArmMaxExpr + N'
    FROM ' + @ArmBase + N' AS b;';

                            EXEC sys.sp_executesql @sql, N'@outLo DATE OUTPUT, @outHi DATE OUTPUT', @outLo = @lo OUTPUT, @outHi = @hi OUTPUT;
                        END

                    IF (@lo IS NULL)
                        BEGIN
                            INSERT INTO #Result (TablePair, Issue, KeyValues, ColumnName, ArmValue, MakoValue)
                                VALUES (@Pair, 'SUMMARY', N'(arm holds no rows - nothing compared)', @MakoTable, N'0 arm row(s)', NULL);
                        END
                    ELSE
                        BEGIN
                            -- ---- generated lists ------------------------------------------------
                            SELECT @KeyListA = STRING_AGG(CAST(N'a.' + QUOTENAME(k.Col) AS NVARCHAR(MAX)), N', ') WITHIN GROUP (ORDER BY k.Ord),
                                   @KeyListM = STRING_AGG(CAST(CASE
                                                                   WHEN m.ColName IS NOT NULL THEN N'd.' + QUOTENAME(k.Col)
                                                                   ELSE k.AbsentExpr + N' AS ' + QUOTENAME(k.Col)
                                                               END AS NVARCHAR(MAX)), N', ') WITHIN GROUP (ORDER BY k.Ord),
                                   @KeyCols = STRING_AGG(CAST(QUOTENAME(k.Col) AS NVARCHAR(MAX)), N', ') WITHIN GROUP (ORDER BY k.Ord),
                                   @KeyColsD = STRING_AGG(CAST(N'd.' + QUOTENAME(k.Col) AS NVARCHAR(MAX)), N', ') WITHIN GROUP (ORDER BY k.Ord),
                                   @KeyJoin = STRING_AGG(CAST(N'd.' + QUOTENAME(k.Col) + N' = a.' + QUOTENAME(k.Col) AS NVARCHAR(MAX)), N' AND ') WITHIN GROUP (ORDER BY k.Ord),
                                   @KeyExprA = STRING_AGG(CAST(CASE k.Fmt
                                                                   WHEN 'D' THEN N'CONVERT(NVARCHAR(10), a.' + QUOTENAME(k.Col) + N', 23)'
                                                                   WHEN 'T' THEN N'CONVERT(NVARCHAR(19), a.' + QUOTENAME(k.Col) + N', 120)'
                                                                   ELSE N'CONVERT(NVARCHAR(150), a.' + QUOTENAME(k.Col) + N')'
                                                               END AS NVARCHAR(MAX)), N', N''|'', ') WITHIN GROUP (ORDER BY k.Ord),
                                   @KeyExprD = STRING_AGG(CAST(CASE k.Fmt
                                                                   WHEN 'D' THEN N'CONVERT(NVARCHAR(10), d.' + QUOTENAME(k.Col) + N', 23)'
                                                                   WHEN 'T' THEN N'CONVERT(NVARCHAR(19), d.' + QUOTENAME(k.Col) + N', 120)'
                                                                   ELSE N'CONVERT(NVARCHAR(150), d.' + QUOTENAME(k.Col) + N')'
                                                               END AS NVARCHAR(MAX)), N', N''|'', ') WITHIN GROUP (ORDER BY k.Ord)
                                FROM @Keys AS k
                                    LEFT JOIN @MakoCols AS m
                                        ON m.ColName = k.Col
                                WHERE k.Pair = @Pair;

                            SET @KeyExprA = N'CONCAT(' + @KeyExprA + N')';
                            SET @KeyExprD = N'CONCAT(' + @KeyExprD + N')';

                            SELECT @ValListA = STRING_AGG(CAST(N'a.' + QUOTENAME(v.Col) AS NVARCHAR(MAX)), N', ') WITHIN GROUP (ORDER BY v.Ord),
                                   @ValListM = STRING_AGG(CAST(N'd.' + QUOTENAME(v.Col) AS NVARCHAR(MAX)), N', ') WITHIN GROUP (ORDER BY v.Ord),
                                   @ValuesClause = STRING_AGG(CAST(
                                                         N'                (N''' + v.Col + N''', '
                                                       + CASE
                                                             WHEN v.Kind IN ('N', 'P') THEN
                                                                   N'CONVERT(NVARCHAR(1000), CAST(a.' + QUOTENAME(v.Col) + N' AS FLOAT), 3), '
                                                                 + N'CONVERT(NVARCHAR(1000), CAST(d.' + QUOTENAME(v.Col) + N' AS FLOAT), 3), '
                                                                 + N'CASE WHEN a.' + QUOTENAME(v.Col) + N' IS NULL AND d.' + QUOTENAME(v.Col) + N' IS NULL THEN 0 '
                                                                 + N'WHEN a.' + QUOTENAME(v.Col) + N' IS NULL OR d.' + QUOTENAME(v.Col) + N' IS NULL THEN 1 '
                                                                 + N'WHEN CAST(a.' + QUOTENAME(v.Col) + N' AS FLOAT) <> CAST(d.' + QUOTENAME(v.Col) + N' AS FLOAT) THEN 1 ELSE 0 END, '
                                                             WHEN v.Kind = 'T' THEN
                                                                   N'CONVERT(NVARCHAR(1000), a.' + QUOTENAME(v.Col) + N'), '
                                                                 + N'CONVERT(NVARCHAR(1000), d.' + QUOTENAME(v.Col) + N'), '
                                                                 + N'CASE WHEN a.' + QUOTENAME(v.Col) + N' IS NULL AND d.' + QUOTENAME(v.Col) + N' IS NULL THEN 0 '
                                                                 + N'WHEN a.' + QUOTENAME(v.Col) + N' IS NULL OR d.' + QUOTENAME(v.Col) + N' IS NULL THEN 1 '
                                                                 + N'WHEN a.' + QUOTENAME(v.Col) + N' COLLATE Latin1_General_BIN2 <> d.' + QUOTENAME(v.Col) + N' THEN 1 ELSE 0 END, '
                                                             ELSE
                                                                   N'CONVERT(NVARCHAR(1000), a.' + QUOTENAME(v.Col) + N'), '
                                                                 + N'CONVERT(NVARCHAR(1000), d.' + QUOTENAME(v.Col) + N'), '
                                                                 + N'CASE WHEN a.' + QUOTENAME(v.Col) + N' IS NULL AND d.' + QUOTENAME(v.Col) + N' IS NULL THEN 0 '
                                                                 + N'WHEN a.' + QUOTENAME(v.Col) + N' IS NULL OR d.' + QUOTENAME(v.Col) + N' IS NULL THEN 1 '
                                                                 + N'WHEN a.' + QUOTENAME(v.Col) + N' <> d.' + QUOTENAME(v.Col) + N' THEN 1 ELSE 0 END, '
                                                         END
                                                       + CASE
                                                             WHEN v.Kind = 'P' THEN
                                                                   N'CAST(CASE WHEN a.' + QUOTENAME(v.Col) + N' IS NOT NULL AND d.' + QUOTENAME(v.Col) + N' IS NOT NULL '
                                                                 + N'AND ROUND(CAST(a.' + QUOTENAME(v.Col) + N' AS FLOAT), 2) = ROUND(CAST(d.' + QUOTENAME(v.Col) + N' AS FLOAT), 2) '
                                                                 + N'THEN ''REAL_ROUNDING'' END AS VARCHAR(20)))'
                                                             ELSE N'CAST(NULL AS VARCHAR(20)))'
                                                         END
                                                     AS NVARCHAR(MAX)), N',' + NCHAR(13) + NCHAR(10)) WITHIN GROUP (ORDER BY v.Ord)
                                FROM @Vals AS v
                                WHERE v.Pair = @Pair
                                  AND EXISTS (
                                        SELECT 1
                                            FROM @MakoCols AS m
                                            WHERE m.ColName = v.Col
                                      );

                            -- FALLBACK_POSTING (forecasts): the posting lies in a fall-back day's repeated hour.
                            -- The generated subqueries are laid out over several lines (sql-formatting
                            -- Rule 2), so the batch reads like hand-written SQL in a trace.
                            SET @FallbackA = N'EXISTS (
                SELECT 1
                    FROM arm.CentralCalendar AS c
                    WHERE CONVERT(DATETIME2(0), a.PostedDateTime) >= c.RepeatFromWall
                      AND CONVERT(DATETIME2(0), a.PostedDateTime) < c.DstEndWall
              )';
                            SET @FallbackD = REPLACE(@FallbackA, N'a.PostedDateTime', N'd.PostedDateTime');

                            SET @ClassMissMako = CASE
                                                     WHEN @IsForecast = 1 AND @GroupJoin <> N'' THEN
                                                           N'CASE WHEN ' + @FallbackA + N' THEN ''FALLBACK_POSTING''
            WHEN NOT EXISTS (
                SELECT 1
                    FROM #m AS g
                    WHERE ' + @GroupJoin + N'
              ) THEN ''LEGACY_GAP''
       END'
                                                     WHEN @GroupJoin <> N'' THEN
                                                           N'CASE WHEN NOT EXISTS (
                SELECT 1
                    FROM #m AS g
                    WHERE ' + @GroupJoin + N'
              ) THEN ''LEGACY_GAP''
       END'
                                                     ELSE N'CAST(NULL AS VARCHAR(20))'
                                                 END;
                            SET @ClassMissArm = CASE
                                                    WHEN @IsForecast = 1 THEN N'CASE WHEN ' + @FallbackD + N' THEN ''FALLBACK_POSTING'' END'
                                                    ELSE N'CAST(NULL AS VARCHAR(20))'
                                                END;
                            SET @ClassDiff = CASE
                                                 WHEN @IsForecast = 1 THEN N'CASE WHEN ' + @FallbackA + N' THEN ''FALLBACK_POSTING'' ELSE v.Cls END'
                                                 ELSE N'v.Cls'
                                             END;

                            -- ---- one batch per pair: copy both windows into tempdb once, compare there
                            SET @sql = N'
DECLARE @loW DATETIME2(0) = CONVERT(DATETIME2(0), @lo),
        @hiW DATETIME2(0) = DATEADD(DAY, 1, CONVERT(DATETIME2(0), @hi));

SELECT ' + @KeyListA + N', ' + @ValListA + N'
    INTO #a
    FROM ' + @ArmSource + N' AS a
    WHERE a.IsDeleted = 0
      AND a.' + QUOTENAME(@DateCol) + N' >= CONVERT(' + @DateType + N', @lo)
      AND a.' + QUOTENAME(@DateCol) + N' < CONVERT(' + @DateType + N', DATEADD(DAY, 1, @hi));

SELECT ' + @KeyListM + N', ' + @ValListM + N'
    INTO #m
    FROM ' + @MakoTable + N' AS d
    WHERE d.' + QUOTENAME(@DateCol) + N' >= CONVERT(' + @DateType + N', @lo)
      AND d.' + QUOTENAME(@DateCol) + N' < CONVERT(' + @DateType + N', DATEADD(DAY, 1, @hi));

CREATE CLUSTERED INDEX cx_a ON #a (' + @KeyCols + N');
CREATE CLUSTERED INDEX cx_m ON #m (' + @KeyCols + N');

SELECT @outArm = COUNT_BIG(*)
    FROM #a;

SELECT @outMako = COUNT_BIG(*)
    FROM #m;

SELECT ' + @KeyExprD + N' AS KeyValues, COUNT(*) AS N
    INTO #dup
    FROM #m AS d
    GROUP BY ' + @KeyColsD + N'
    HAVING COUNT(*) > 1;

INSERT INTO #Result (TablePair, Issue, KeyValues, ColumnName, ArmValue, MakoValue, Class)
    SELECT TOP (@cap) @pair, ''DUPLICATE_IN_MAKO'', x.KeyValues, NULL, NULL, CONCAT(x.N, N'' Mako rows''), ''DUPLICATE_IN_MAKO''
        FROM #dup AS x
        ORDER BY x.KeyValues;

SELECT @outDup = COUNT_BIG(*)
    FROM #dup;

SELECT ' + @KeyExprA + N' AS KeyValues,
       ' + @ClassMissMako + N' AS Cls
    INTO #mm
    FROM #a AS a
    WHERE NOT EXISTS (
            SELECT 1
                FROM #m AS d
                WHERE ' + @KeyJoin + N'
          );

INSERT INTO #Result (TablePair, Issue, KeyValues, ColumnName, ArmValue, MakoValue, Class)
    SELECT TOP (@cap) @pair, ''MISSING_IN_MAKO'', x.KeyValues, NULL, NULL, NULL, x.Cls
        FROM #mm AS x
        ORDER BY x.KeyValues;

SELECT @outMissMako = COUNT_BIG(*),
       @outMissMakoGap = ISNULL(SUM(CASE WHEN x.Cls = ''LEGACY_GAP'' THEN 1 ELSE 0 END), 0),
       @outMissMakoFb = ISNULL(SUM(CASE WHEN x.Cls = ''FALLBACK_POSTING'' THEN 1 ELSE 0 END), 0)
    FROM #mm AS x;

SELECT ' + @KeyExprD + N' AS KeyValues,
       ' + @ClassMissArm + N' AS Cls
    INTO #ma
    FROM #m AS d
    WHERE NOT EXISTS (
            SELECT 1
                FROM #a AS a
                WHERE ' + @KeyJoin + N'
          );

INSERT INTO #Result (TablePair, Issue, KeyValues, ColumnName, ArmValue, MakoValue, Class)
    SELECT TOP (@cap) @pair, ''MISSING_IN_ARM'', x.KeyValues, NULL, NULL, NULL, x.Cls
        FROM #ma AS x
        ORDER BY x.KeyValues;

SELECT @outMissArm = COUNT_BIG(*),
       @outMissArmFb = ISNULL(SUM(CASE WHEN x.Cls = ''FALLBACK_POSTING'' THEN 1 ELSE 0 END), 0)
    FROM #ma AS x;

SELECT ' + @KeyExprA + N' AS KeyValues, v.ColumnName, v.ArmValue, v.MakoValue,
       ' + @ClassDiff + N' AS Cls
    INTO #vd
    FROM #a AS a
        JOIN #m AS d
            ON ' + @KeyJoin + N'
        CROSS APPLY (
            VALUES
' + @ValuesClause + N'
        ) AS v (ColumnName, ArmValue, MakoValue, IsDiff, Cls)
    WHERE v.IsDiff = 1;

INSERT INTO #Result (TablePair, Issue, KeyValues, ColumnName, ArmValue, MakoValue, Class)
    SELECT TOP (@cap) @pair, ''VALUE_DIFF'', x.KeyValues, x.ColumnName, x.ArmValue, x.MakoValue, x.Cls
        FROM #vd AS x
        ORDER BY x.KeyValues, x.ColumnName;

SELECT @outDiffs = COUNT_BIG(*),
       @outDiffsReal = ISNULL(SUM(CASE WHEN x.Cls = ''REAL_ROUNDING'' THEN 1 ELSE 0 END), 0),
       @outDiffsFb = ISNULL(SUM(CASE WHEN x.Cls = ''FALLBACK_POSTING'' THEN 1 ELSE 0 END), 0)
    FROM #vd AS x;';

                            EXEC sys.sp_executesql @sql,
                                 N'@cap INT, @pair SYSNAME, @lo DATE, @hi DATE,
                                   @outArm BIGINT OUTPUT, @outMako BIGINT OUTPUT, @outDup BIGINT OUTPUT,
                                   @outMissMako BIGINT OUTPUT, @outMissMakoGap BIGINT OUTPUT, @outMissMakoFb BIGINT OUTPUT,
                                   @outMissArm BIGINT OUTPUT, @outMissArmFb BIGINT OUTPUT,
                                   @outDiffs BIGINT OUTPUT, @outDiffsReal BIGINT OUTPUT, @outDiffsFb BIGINT OUTPUT',
                                 @cap = @MaxRowsPerIssue, @pair = @Pair, @lo = @lo, @hi = @hi,
                                 @outArm = @ArmRows OUTPUT, @outMako = @MakoRows OUTPUT, @outDup = @Dups OUTPUT,
                                 @outMissMako = @MissMako OUTPUT, @outMissMakoGap = @MissMakoGap OUTPUT, @outMissMakoFb = @MissMakoFb OUTPUT,
                                 @outMissArm = @MissArm OUTPUT, @outMissArmFb = @MissArmFb OUTPUT,
                                 @outDiffs = @Diffs OUTPUT, @outDiffsReal = @DiffsReal OUTPUT, @outDiffsFb = @DiffsFb OUTPUT;

                            SET @AbsentKeys = NULL;

                            SELECT @AbsentKeys = STRING_AGG(CAST(k.Col AS NVARCHAR(MAX)), N', ')
                                FROM @Keys AS k
                                WHERE k.Pair = @Pair
                                  AND k.AbsentExpr IS NOT NULL
                                  AND NOT EXISTS (
                                        SELECT 1
                                            FROM @MakoCols AS m
                                            WHERE m.ColName = k.Col
                                      );

                            INSERT INTO #Result (TablePair, Issue, KeyValues, ColumnName, ArmValue, MakoValue)
                                VALUES (@Pair, 'SUMMARY',
                                        CONCAT(@DateCol, N' ', CONVERT(CHAR(10), @lo, 23), N'..', CONVERT(CHAR(10), @hi, 23),
                                               CASE
                                                   WHEN @SkippedVals IS NOT NULL THEN CONCAT(N' (not in Mako yet, not compared: ', @SkippedVals, N')')
                                                   ELSE N''
                                               END,
                                               CASE
                                                   WHEN @AbsentKeys IS NOT NULL THEN CONCAT(N' (key column not in Mako yet, read as 0 there: ', @AbsentKeys, N')')
                                                   ELSE N''
                                               END),
                                        @MakoTable,
                                        CONCAT(@ArmRows, N' arm row(s)'),
                                        CONCAT(@MakoRows, N' Mako row(s); MISSING_IN_MAKO ', @MissMako, N' (LEGACY_GAP ', @MissMakoGap,
                                               N', FALLBACK_POSTING ', @MissMakoFb, N'); MISSING_IN_ARM ', @MissArm, N' (FALLBACK_POSTING ', @MissArmFb,
                                               N'); VALUE_DIFF cells ', @Diffs, N' (REAL_ROUNDING ', @DiffsReal, N', FALLBACK_POSTING ', @DiffsFb,
                                               N'); DUPLICATE_IN_MAKO keys ', @Dups));
                        END
                END

            FETCH NEXT FROM pair_cur
                INTO @Ord, @Pair, @ArmSource, @MakoTable, @DateCol, @DateType, @ArmBase, @ArmMinExpr, @ArmMaxExpr, @GroupJoin, @IsForecast, @RequiresDate;
        END

    CLOSE pair_cur;
    DEALLOCATE pair_cur;

    SELECT r.TablePair, r.Issue, r.KeyValues, r.ColumnName, r.ArmValue, r.MakoValue, r.Class
        FROM #Result AS r
        ORDER BY r.TablePair,
                 CASE r.Issue
                     WHEN 'SUMMARY' THEN 0
                     WHEN 'DUPLICATE_IN_MAKO' THEN 1
                     WHEN 'MISSING_IN_MAKO' THEN 2
                     WHEN 'MISSING_IN_ARM' THEN 3
                     ELSE 4
                 END,
                 r.Seq;
END
GO
