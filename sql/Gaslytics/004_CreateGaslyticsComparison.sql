USE [Gaslytics];
GO

-- =====================================================================================
-- Gaslytics 004 - arm.usp_CompareArmToMako (design P9)
--
-- WHERE IT RUNS    ARMH-OPSDB01 / database Gaslytics. The proc READS Mako; it never writes
--                  it. Every Mako reference is dynamic SQL, so creating the proc does not
--                  depend on Mako's shape (it works before and after H1/H2b).
-- WHAT IT CHANGES  CREATE OR ALTER of arm.usp_CompareArmToMako. Nothing else.
-- ORDER (§9)       Step 2, after 003. Used daily in the shadow (step 5) and after the switch
--                  (step 9). Dropped later with the legacy objects (step 12).
-- RE-RUNNABLE      Yes. REVERT: DROP PROCEDURE arm.usp_CompareArmToMako.
--
-- Output: one result set in the shape of the repo's arm.usp_CompareArmToDbo -
--   (TablePair, Issue, KeyValues, ColumnName, ArmValue, MakoValue), Issue one of
--   MISSING_IN_MAKO  a live arm key absent from the Mako table (within the window)
--   MISSING_IN_ARM   a Mako key with no live arm row (within the window)
--   VALUE_DIFF       one row per differing column of a key-matched pair
--   SUMMARY          per pair: the window, the Mako table, both row counts.
-- Only LIVE arm rows (IsDeleted = 0) are compared. Each arm value is converted exactly as
-- Mako.DLP.merge_gaslytics converts it (DECIMAL -> FLOAT, BIT pointIsActive -> 'True'/'False',
-- BIGINT pipelineOperatorId -> NVARCHAR, ModelId INT -> NVARCHAR), then compared typed and
-- NULL-safe. Not compared: lastModifiedDate (the vendor re-stamps without changing values,
-- API §3.7), componentCreateDate below whole seconds (the legacy stored it without
-- milliseconds), and Mako's own columns (Id, RecordDate, API_Log_Id, ReportDate, conduit_*).
--
-- Parameters
--   @Date / @DateTo    the window on FlowDate (forecast: ForecastDate). @Date alone = one day.
--                      Both NULL = the arm table's own live MIN..MAX. ⚠ For PipelineFlows that
--                      is all of history (~200M rows); in the shadow pass a day, e.g.
--                      EXEC arm.usp_CompareArmToMako @Date = '2026-12-14', @TablePair = N'PipelineFlows';
--   @TablePair         PipelineFlows | MarketBalances | DemandForecast; NULL = all three.
--   @MakoFlowsTable    NULL = auto: the rebuilt V1 (vendor.Gaslytics_Pipeline_Flows) once it
--                      carries dlp_last_update (after H2b), else V2 (the shadow gate, §9
--                      step 5). Or name one of Gaslytics_Pipeline_Flows, _V2, _Old.
--   @ForecastLegacyRowsOnly  NULL = auto: 1 (compare only the legacy 14-row slice: Western,
--                      Forecast, Power) until Mako.DLP.merge_gaslytics has written the 14-day
--                      table; 0 afterwards (full vintages on both sides).
-- Expected shadow results are listed in design §9 step 5.
-- =====================================================================================

CREATE OR ALTER PROCEDURE arm.usp_CompareArmToMako
    @Date                   DATE    = NULL,
    @DateTo                 DATE    = NULL,
    @TablePair              SYSNAME = NULL,
    @MaxRowsPerIssue        INT     = 1000,
    @MakoFlowsTable         SYSNAME = NULL,
    @ForecastLegacyRowsOnly BIT     = NULL
AS
BEGIN
    SET NOCOUNT ON;

    DECLARE @sql        NVARCHAR(MAX),
            @valueList  NVARCHAR(MAX),
            @Flag       BIT,
            @Ord        INT,
            @Pair       SYSNAME,
            @ArmTable   NVARCHAR(200),
            @MakoTable  NVARCHAR(200),
            @ArmDate    NVARCHAR(100),
            @MakoDate   NVARCHAR(100),
            @ArmFilter  NVARCHAR(400),
            @MakoFilter NVARCHAR(400),
            @KeyJoin    NVARCHAR(1000),
            @KeyExprA   NVARCHAR(1000),
            @KeyExprM   NVARCHAR(1000),
            @lo         DATE,
            @hi         DATE,
            @ArmRows    BIGINT,
            @MakoRows   BIGINT;

    IF (@TablePair IS NOT NULL AND @TablePair NOT IN (N'PipelineFlows', N'MarketBalances', N'DemandForecast'))
        BEGIN
            THROW 51610, N'arm.usp_CompareArmToMako: @TablePair must be PipelineFlows, MarketBalances, DemandForecast or NULL.', 1;
        END

    IF (@MaxRowsPerIssue IS NULL OR @MaxRowsPerIssue < 1)
        BEGIN
            SET @MaxRowsPerIssue = 1000;
        END

    IF (@Date IS NULL AND @DateTo IS NOT NULL)
        BEGIN
            THROW 51610, N'arm.usp_CompareArmToMako: @DateTo needs @Date.', 1;
        END

    -- ---- which Mako pipeline-flows table ------------------------------------------------
    IF (@MakoFlowsTable IS NULL)
        BEGIN
            SET @Flag = 0;

            EXEC sp_executesql
                N'SELECT @x = COUNT(*)
                      FROM Mako.sys.columns AS c
                      WHERE c.object_id = OBJECT_ID(N''Mako.vendor.Gaslytics_Pipeline_Flows'')
                        AND c.name = N''dlp_last_update'';',
                N'@x BIT OUTPUT',
                @x = @Flag OUTPUT;

            SET @MakoFlowsTable = CASE
                                      WHEN @Flag = 1 THEN N'Gaslytics_Pipeline_Flows'
                                      ELSE N'Gaslytics_Pipeline_Flows_V2'
                                  END;
        END

    IF (@MakoFlowsTable NOT IN (N'Gaslytics_Pipeline_Flows', N'Gaslytics_Pipeline_Flows_V2', N'Gaslytics_Pipeline_Flows_Old'))
        BEGIN
            THROW 51610, N'arm.usp_CompareArmToMako: @MakoFlowsTable must be Gaslytics_Pipeline_Flows, Gaslytics_Pipeline_Flows_V2 or Gaslytics_Pipeline_Flows_Old.', 1;
        END

    -- ---- legacy 14-row slice or full vintages ---------------------------------------------
    IF (@ForecastLegacyRowsOnly IS NULL)
        BEGIN
            SET @Flag = 0;

            EXEC sp_executesql
                N'SELECT @x = COUNT(*)
                      FROM Mako.sys.columns AS c
                      WHERE c.object_id = OBJECT_ID(N''Mako.vendor.Gaslytics_14_Day_Ahead'')
                        AND c.name = N''dlp_last_update'';',
                N'@x BIT OUTPUT',
                @x = @Flag OUTPUT;

            IF (@Flag = 1)
                BEGIN
                    -- Dynamic: the column does not exist before H1, and a static reference
                    -- would fail to compile.
                    EXEC sp_executesql
                        N'SELECT @x = CASE
                                          WHEN EXISTS (
                                                  SELECT 1
                                                      FROM Mako.vendor.Gaslytics_14_Day_Ahead
                                                      WHERE dlp_last_update IS NOT NULL
                                              ) THEN 1
                                          ELSE 0
                                      END;',
                        N'@x BIT OUTPUT',
                        @x = @Flag OUTPUT;
                END

            SET @ForecastLegacyRowsOnly = CASE
                                              WHEN @Flag = 1 THEN 0
                                              ELSE 1
                                          END;
        END

    -- ---- pairs ---------------------------------------------------------------------------
    DECLARE @Pairs TABLE
    (
        Ord        INT            NOT NULL PRIMARY KEY,
        Pair       SYSNAME        NOT NULL,
        ArmTable   NVARCHAR(200)  NOT NULL,
        MakoTable  NVARCHAR(200)  NOT NULL,
        ArmDate    NVARCHAR(100)  NOT NULL,
        MakoDate   NVARCHAR(100)  NOT NULL,
        ArmFilter  NVARCHAR(400)  NOT NULL,
        MakoFilter NVARCHAR(400)  NOT NULL,
        KeyJoin    NVARCHAR(1000) NOT NULL,
        KeyExprA   NVARCHAR(1000) NOT NULL,
        KeyExprM   NVARCHAR(1000) NOT NULL
    );

    INSERT INTO @Pairs (Ord, Pair, ArmTable, MakoTable, ArmDate, MakoDate, ArmFilter, MakoFilter, KeyJoin, KeyExprA, KeyExprM)
        VALUES
            (1, N'DemandForecast', N'arm.DemandForecast', N'Mako.vendor.Gaslytics_14_Day_Ahead',
             N'a.ForecastDate', N'd.forecastDate',
             CASE
                 WHEN @ForecastLegacyRowsOnly = 1 THEN N' AND a.Subregion = N''Western'' AND a.MarketType = N''Forecast'' AND a.ModelType = N''Power'''
                 ELSE N''
             END,
             CASE
                 WHEN @ForecastLegacyRowsOnly = 1 THEN N' AND d.subregion = N''Western'' AND d.marketType = N''Forecast'' AND d.modelType = N''Power'''
                 ELSE N''
             END,
             N'd.forecastDate = a.ForecastDate AND d.flowDate = CAST(a.FlowDate AS DATETIME) AND d.modelId = CAST(a.ModelId AS NVARCHAR(150))',
             N'CONCAT(CONVERT(CHAR(10), a.ForecastDate, 23), N''|'', CONVERT(CHAR(10), a.FlowDate, 23), N''|'', a.ModelId)',
             N'CONCAT(CONVERT(CHAR(10), d.forecastDate, 23), N''|'', CONVERT(CHAR(10), d.flowDate, 23), N''|'', d.modelId)'),
            (2, N'PipelineFlows', N'arm.PipelineFlows', N'Mako.vendor.' + QUOTENAME(@MakoFlowsTable),
             N'a.FlowDate', N'd.flowDate',
             N'',
             N'',
             N'd.flowDate = a.FlowDate AND d.dateFrequency = a.DateFrequency AND d.nominationCycle = a.NominationCycle'
             + N' AND d.pipelineId = a.PipelineId AND d.componentPointId = a.ComponentPointId AND d.locationTypeCode = a.LocationTypeCode',
             N'CONCAT(CONVERT(CHAR(10), a.FlowDate, 23), N''|'', a.DateFrequency, N''|'', a.NominationCycle, N''|'', a.PipelineId, N''|'', a.ComponentPointId, N''|'', a.LocationTypeCode)',
             N'CONCAT(CONVERT(CHAR(10), d.flowDate, 23), N''|'', d.dateFrequency, N''|'', d.nominationCycle, N''|'', d.pipelineId, N''|'', d.componentPointId, N''|'', d.locationTypeCode)'),
            (3, N'MarketBalances', N'arm.MarketBalances', N'Mako.vendor.Gaslytics_Market_Balances',
             N'a.FlowDate', N'd.flowDate',
             N' AND a.DateFrequency = N''Daily''',   -- Mako receives Daily only (O5)
             N'',
             N'd.flowDate = a.FlowDate AND d.dateFrequency = a.DateFrequency AND d.geographyPovId = a.GeographyPovId'
             + N' AND d.concept = a.Concept AND d.category = a.Category AND d.rowOrderRanking = a.RowOrderRanking',
             N'CONCAT(CONVERT(CHAR(10), a.FlowDate, 23), N''|'', a.DateFrequency, N''|'', a.GeographyPovId, N''|'', a.Concept, N''|'', a.Category, N''|'', a.RowOrderRanking)',
             N'CONCAT(CONVERT(CHAR(10), d.flowDate, 23), N''|'', d.dateFrequency, N''|'', d.geographyPovId, N''|'', d.concept, N''|'', d.category, N''|'', d.rowOrderRanking)');

    IF (@TablePair IS NOT NULL)
        BEGIN
            DELETE FROM @Pairs
                WHERE Pair <> @TablePair;
        END

    -- ---- value columns: Mako column, arm value in the Mako type, Mako value ---------------
    DECLARE @Cols TABLE
    (
        Pair     SYSNAME       NOT NULL,
        Ord      INT           NOT NULL,
        ColName  SYSNAME       NOT NULL,
        ArmExpr  NVARCHAR(400) NOT NULL,
        MakoExpr NVARCHAR(400) NOT NULL,
        PRIMARY KEY (Pair, Ord)
    );

    INSERT INTO @Cols (Pair, Ord, ColName, ArmExpr, MakoExpr)
        VALUES
            (N'DemandForecast',  1, N'dateFrequency',      N'a.DateFrequency',                     N'd.dateFrequency'),
            (N'DemandForecast',  2, N'dateFrequencyDesc',  N'a.DateFrequencyDesc',                 N'd.dateFrequencyDesc'),
            (N'DemandForecast',  3, N'modelType',          N'a.ModelType',                         N'd.modelType'),
            (N'DemandForecast',  4, N'modelTypeId',        N'a.ModelTypeId',                       N'd.modelTypeId'),
            (N'DemandForecast',  5, N'marketType',         N'a.MarketType',                        N'd.marketType'),
            (N'DemandForecast',  6, N'marketTypeId',       N'a.MarketTypeId',                      N'd.marketTypeId'),
            (N'DemandForecast',  7, N'functionType',       N'a.FunctionType',                      N'd.functionType'),
            (N'DemandForecast',  8, N'functionTypeId',     N'a.FunctionTypeId',                    N'd.functionTypeId'),
            (N'DemandForecast',  9, N'pointOfView',        N'a.PointOfView',                       N'd.pointOfView'),
            (N'DemandForecast', 10, N'domain',             N'a.Domain',                            N'd.domain'),
            (N'DemandForecast', 11, N'domainId',           N'a.DomainId',                          N'd.domainId'),
            (N'DemandForecast', 12, N'region',             N'a.Region',                            N'd.region'),
            (N'DemandForecast', 13, N'regionId',           N'a.RegionId',                          N'd.regionId'),
            (N'DemandForecast', 14, N'subregion',          N'a.Subregion',                         N'd.subregion'),
            (N'DemandForecast', 15, N'subregionId',        N'a.SubregionId',                       N'd.subregionId'),
            (N'DemandForecast', 16, N'uom',                N'a.Uom',                               N'd.uom'),
            (N'DemandForecast', 17, N'volume',             N'CAST(a.Volume AS FLOAT)',             N'd.volume'),

            (N'PipelineFlows',   1, N'dateFrequencyDesc',       N'a.DateFrequencyDesc',                              N'd.dateFrequencyDesc'),
            (N'PipelineFlows',   2, N'legacyPointLogicPointId', N'a.LegacyPointLogicPointId',                        N'd.legacyPointLogicPointId'),
            (N'PipelineFlows',   3, N'legacyPointLogicLciId',   N'a.LegacyPointLogicLciId',                          N'd.legacyPointLogicLciId'),
            (N'PipelineFlows',   4, N'legacyBentekPointId',     N'a.LegacyBentekPointId',                            N'd.legacyBentekPointId'),
            (N'PipelineFlows',   5, N'componentCreateDate',     N'CONVERT(CHAR(19), a.ComponentCreateDate, 126)',    N'CONVERT(CHAR(19), d.componentCreateDate, 126)'),
            (N'PipelineFlows',   6, N'pipelineOperatorId',      N'CAST(a.PipelineOperatorId AS NVARCHAR(150))',      N'd.pipelineOperatorId'),
            (N'PipelineFlows',   7, N'pipelineOperatorName',    N'a.PipelineOperatorName',                           N'd.pipelineOperatorName'),
            (N'PipelineFlows',   8, N'pipelineName',            N'a.PipelineName',                                   N'd.pipelineName'),
            (N'PipelineFlows',   9, N'pointName',               N'a.PointName',                                      N'd.pointName'),
            (N'PipelineFlows',  10, N'meterTypePrimary',        N'a.MeterTypePrimary',                               N'd.meterTypePrimary'),
            (N'PipelineFlows',  11, N'meterTypeIdPrimary',      N'a.MeterTypeIdPrimary',                             N'd.meterTypeIdPrimary'),
            (N'PipelineFlows',  12, N'meterTypeIdSecondary',    N'a.MeterTypeIdSecondary',                           N'd.meterTypeIdSecondary'),
            (N'PipelineFlows',  13, N'meterTypeSecondary',      N'a.MeterTypeSecondary',                             N'd.meterTypeSecondary'),
            (N'PipelineFlows',  14, N'locationDescription',     N'a.LocationDescription',                            N'd.locationDescription'),
            (N'PipelineFlows',  15, N'locationTypeId',          N'a.LocationTypeId',                                 N'd.locationTypeId'),
            (N'PipelineFlows',  16, N'flowDirection',           N'a.FlowDirection',                                  N'd.flowDirection'),
            (N'PipelineFlows',  17, N'flowDirectionCode',       N'a.FlowDirectionCode',                              N'd.flowDirectionCode'),
            (N'PipelineFlows',  18, N'flowDirectionId',         N'a.FlowDirectionId',                                N'd.flowDirectionId'),
            (N'PipelineFlows',  19, N'zone',                    N'a.Zone',                                           N'd.zone'),
            (N'PipelineFlows',  20, N'companyId',               N'a.CompanyId',                                      N'd.companyId'),
            (N'PipelineFlows',  21, N'connectingParty',         N'a.ConnectingParty',                                N'd.connectingParty'),
            (N'PipelineFlows',  22, N'locProp',                 N'a.LocProp',                                        N'd.locProp'),
            (N'PipelineFlows',  23, N'pointIsActive',           N'CASE a.PointIsActive WHEN 1 THEN N''True'' WHEN 0 THEN N''False'' END', N'd.pointIsActive'),
            (N'PipelineFlows',  24, N'domain',                  N'a.Domain',                                         N'd.domain'),
            (N'PipelineFlows',  25, N'domainId',                N'a.DomainId',                                       N'd.domainId'),
            (N'PipelineFlows',  26, N'regionId',                N'a.RegionId',                                       N'd.regionId'),
            (N'PipelineFlows',  27, N'region',                  N'a.Region',                                         N'd.region'),
            (N'PipelineFlows',  28, N'subregionId',             N'a.SubregionId',                                    N'd.subregionId'),
            (N'PipelineFlows',  29, N'subregion',               N'a.Subregion',                                      N'd.subregion'),
            (N'PipelineFlows',  30, N'stateId',                 N'a.StateId',                                        N'd.stateId'),
            (N'PipelineFlows',  31, N'state',                   N'a.State',                                          N'd.state'),
            (N'PipelineFlows',  32, N'countyId',                N'a.CountyId',                                       N'd.countyId'),
            (N'PipelineFlows',  33, N'county',                  N'a.County',                                         N'd.county'),
            (N'PipelineFlows',  34, N'producingArea',           N'a.ProducingArea',                                  N'd.producingArea'),
            (N'PipelineFlows',  35, N'producingAreaId',         N'a.ProducingAreaId',                                N'd.producingAreaId'),
            (N'PipelineFlows',  36, N'latitude',                N'CAST(a.Latitude AS FLOAT)',                        N'd.latitude'),
            (N'PipelineFlows',  37, N'longitude',               N'CAST(a.Longitude AS FLOAT)',                       N'd.longitude'),
            (N'PipelineFlows',  38, N'designCapacity',          N'CAST(a.DesignCapacity AS FLOAT)',                  N'd.designCapacity'),
            (N'PipelineFlows',  39, N'uom',                     N'a.Uom',                                            N'd.uom'),
            (N'PipelineFlows',  40, N'operationalCapacity',     N'CAST(a.OperationalCapacity AS FLOAT)',             N'd.operationalCapacity'),
            (N'PipelineFlows',  41, N'scheduledVolume',         N'CAST(a.ScheduledVolume AS FLOAT)',                 N'd.scheduledVolume'),
            (N'PipelineFlows',  42, N'utilization',             N'CAST(a.Utilization AS FLOAT)',                     N'd.utilization'),
            (N'PipelineFlows',  43, N'bestAvailable',           N'a.BestAvailable',                                  N'd.bestAvailable'),

            (N'MarketBalances',  1, N'dateFrequencyDesc',  N'a.DateFrequencyDesc',                 N'd.dateFrequencyDesc'),
            (N'MarketBalances',  2, N'domain',             N'a.Domain',                            N'd.domain'),
            (N'MarketBalances',  3, N'domainId',           N'a.DomainId',                          N'd.domainId'),
            (N'MarketBalances',  4, N'region',             N'a.Region',                            N'd.region'),
            (N'MarketBalances',  5, N'regionId',           N'a.RegionId',                          N'd.regionId'),
            (N'MarketBalances',  6, N'subregion',          N'a.Subregion',                         N'd.subregion'),
            (N'MarketBalances',  7, N'subregionId',        N'a.SubregionId',                       N'd.subregionId'),
            (N'MarketBalances',  8, N'geographyType',      N'a.GeographyType',                     N'd.geographyType'),
            (N'MarketBalances',  9, N'geographyPov',       N'a.GeographyPov',                      N'd.geographyPov'),
            (N'MarketBalances', 10, N'modelId',            N'a.ModelId',                           N'd.modelId'),
            (N'MarketBalances', 11, N'uom',                N'a.Uom',                               N'd.uom'),
            (N'MarketBalances', 12, N'value',              N'CAST(a.Value AS FLOAT)',              N'd.value');

    CREATE TABLE #Result
    (
        Seq        INT           IDENTITY(1, 1) NOT NULL,
        TablePair  NVARCHAR(128) COLLATE DATABASE_DEFAULT NOT NULL,
        Issue      VARCHAR(16)   NOT NULL,
        KeyValues  NVARCHAR(512) COLLATE DATABASE_DEFAULT NULL,
        ColumnName NVARCHAR(128) COLLATE DATABASE_DEFAULT NULL,
        ArmValue   NVARCHAR(256) COLLATE DATABASE_DEFAULT NULL,
        MakoValue  NVARCHAR(256) COLLATE DATABASE_DEFAULT NULL
    );

    DECLARE pair_cur CURSOR LOCAL FAST_FORWARD FOR
        SELECT p.Ord, p.Pair, p.ArmTable, p.MakoTable, p.ArmDate, p.MakoDate, p.ArmFilter, p.MakoFilter, p.KeyJoin, p.KeyExprA, p.KeyExprM
            FROM @Pairs AS p
            ORDER BY p.Ord;

    OPEN pair_cur;

    FETCH NEXT FROM pair_cur
        INTO @Ord, @Pair, @ArmTable, @MakoTable, @ArmDate, @MakoDate, @ArmFilter, @MakoFilter, @KeyJoin, @KeyExprA, @KeyExprM;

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
                    -- Two statements, so each is an ordered TOP (1) read rather than one scan.
                    SET @sql = N'SELECT @out = MIN(' + @ArmDate + N')
    FROM ' + @ArmTable + N' AS a
    WHERE a.IsDeleted = 0' + @ArmFilter + N';';
                    EXEC sp_executesql @sql, N'@out DATE OUTPUT', @out = @lo OUTPUT;

                    SET @sql = N'SELECT @out = MAX(' + @ArmDate + N')
    FROM ' + @ArmTable + N' AS a
    WHERE a.IsDeleted = 0' + @ArmFilter + N';';
                    EXEC sp_executesql @sql, N'@out DATE OUTPUT', @out = @hi OUTPUT;
                END

            IF (@lo IS NULL)
                BEGIN
                    INSERT INTO #Result (TablePair, Issue, KeyValues, ColumnName, ArmValue, MakoValue)
                        VALUES (@Pair, 'SUMMARY', N'(arm holds no live rows - nothing compared)', @MakoTable, N'0 arm row(s)', NULL);
                END
            ELSE
                BEGIN
                    -- ---- keys present on one side only ------------------------------------
                    SET @sql = N'
INSERT INTO #Result (TablePair, Issue, KeyValues, ColumnName, ArmValue, MakoValue)
    SELECT TOP (@cap) @pair, ''MISSING_IN_MAKO'', ' + @KeyExprA + N', NULL, NULL, NULL
        FROM ' + @ArmTable + N' AS a
        WHERE a.IsDeleted = 0
          AND ' + @ArmDate + N' BETWEEN @lo AND @hi' + @ArmFilter + N'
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
                    FROM ' + @ArmTable + N' AS a
                    WHERE a.IsDeleted = 0
                      AND ' + @KeyJoin + N'
              );';

                    EXEC sp_executesql @sql,
                         N'@cap INT, @pair SYSNAME, @lo DATE, @hi DATE',
                         @cap = @MaxRowsPerIssue, @pair = @Pair, @lo = @lo, @hi = @hi;

                    -- ---- column differences on key-matched rows ---------------------------
                    SET @valueList = NULL;

                    SELECT @valueList = STRING_AGG(CAST(
                               N'(N''' + c.ColName + N''', CONVERT(NVARCHAR(256), ' + c.ArmExpr + N'), CONVERT(NVARCHAR(256), ' + c.MakoExpr + N'), '
                             + N'CASE WHEN (' + c.ArmExpr + N') IS NULL AND (' + c.MakoExpr + N') IS NULL THEN 0 '
                             + N'WHEN (' + c.ArmExpr + N') IS NULL OR (' + c.MakoExpr + N') IS NULL THEN 1 '
                             + N'WHEN (' + c.ArmExpr + N') <> (' + c.MakoExpr + N') THEN 1 ELSE 0 END)'
                           AS NVARCHAR(MAX)), N',' + NCHAR(13) + NCHAR(10)) WITHIN GROUP (ORDER BY c.Ord)
                        FROM @Cols AS c
                        WHERE c.Pair = @Pair;

                    SET @sql = N'
INSERT INTO #Result (TablePair, Issue, KeyValues, ColumnName, ArmValue, MakoValue)
    SELECT TOP (@cap) @pair, ''VALUE_DIFF'', ' + @KeyExprA + N', v.ColumnName, v.ArmValue, v.MakoValue
        FROM ' + @ArmTable + N' AS a
            JOIN ' + @MakoTable + N' AS d
                ON ' + @KeyJoin + N'
            CROSS APPLY (
                VALUES
' + @valueList + N'
            ) AS v (ColumnName, ArmValue, MakoValue, IsDiff)
        WHERE a.IsDeleted = 0
          AND ' + @ArmDate + N' BETWEEN @lo AND @hi' + @ArmFilter + N'
          AND v.IsDiff = 1;';

                    EXEC sp_executesql @sql,
                         N'@cap INT, @pair SYSNAME, @lo DATE, @hi DATE',
                         @cap = @MaxRowsPerIssue, @pair = @Pair, @lo = @lo, @hi = @hi;

                    -- ---- summary ----------------------------------------------------------
                    SET @sql = N'SELECT @out = COUNT_BIG(*)
    FROM ' + @ArmTable + N' AS a
    WHERE a.IsDeleted = 0
      AND ' + @ArmDate + N' BETWEEN @lo AND @hi' + @ArmFilter + N';';
                    EXEC sp_executesql @sql, N'@out BIGINT OUTPUT, @lo DATE, @hi DATE', @out = @ArmRows OUTPUT, @lo = @lo, @hi = @hi;

                    SET @sql = N'SELECT @out = COUNT_BIG(*)
    FROM ' + @MakoTable + N' AS d
    WHERE ' + @MakoDate + N' BETWEEN @lo AND @hi' + @MakoFilter + N';';
                    EXEC sp_executesql @sql, N'@out BIGINT OUTPUT, @lo DATE, @hi DATE', @out = @MakoRows OUTPUT, @lo = @lo, @hi = @hi;

                    INSERT INTO #Result (TablePair, Issue, KeyValues, ColumnName, ArmValue, MakoValue)
                        VALUES (@Pair, 'SUMMARY',
                                CONCAT(SUBSTRING(@ArmDate, 3, 100), N' ', CONVERT(CHAR(10), @lo, 23), N'..', CONVERT(CHAR(10), @hi, 23),
                                       CASE
                                           WHEN @Pair = N'DemandForecast' AND @ForecastLegacyRowsOnly = 1 THEN N' (legacy 14-row slice only)'
                                           WHEN @Pair = N'MarketBalances' THEN N' (Daily only)'
                                           ELSE N''
                                       END),
                                @MakoTable,
                                CONCAT(@ArmRows, N' live arm row(s)'),
                                CONCAT(@MakoRows, N' Mako row(s)'));
                END

            FETCH NEXT FROM pair_cur
                INTO @Ord, @Pair, @ArmTable, @MakoTable, @ArmDate, @MakoDate, @ArmFilter, @MakoFilter, @KeyJoin, @KeyExprA, @KeyExprM;
        END

    CLOSE pair_cur;
    DEALLOCATE pair_cur;

    SELECT r.TablePair, r.Issue, r.KeyValues, r.ColumnName, r.ArmValue, r.MakoValue
        FROM #Result AS r
        ORDER BY r.TablePair,
                 CASE r.Issue WHEN 'SUMMARY' THEN 0 ELSE 1 END,
                 r.Issue,
                 r.Seq;
END
GO
