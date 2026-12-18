USE [Mako];
GO

-- =====================================================================================
-- Gaslytics H4a - Mako: the forecast and market-balances views (design §8.6)
--
-- WHERE IT RUNS    ARMH-OPSDB01 / Mako. 🔒 PROD write: owner only.
-- ORDER (§9)       Step 6, right AFTER H1 (it reads H1's 14-day ReportDate column).
-- WHAT IT CHANGES  CREATE OR ALTER (permissions are kept) of
--   vendor.v_Gaslytics_14_Day_Ahead
--     * the vendor.API_Info_Log join is gone; ReportDate comes from the table (DATE, as
--       before: TRY_CAST(API_Param AS DATE));
--     * WHERE subregion = 'Western' AND marketType = 'Forecast' AND modelType = 'Power' -
--       the legacy URL's own predicate, which returned exactly 14 rows (G1): the table now
--       holds full 8,022-row vintages, the view still shows the legacy 14.
--   vendor.v_Gaslytics_Market_Balances
--     * the join is gone; ReportDate = flowDate. It equalled flowDate on all 2,088,925 rows
--       (API §9.6), and the view already exposed it as DATE (TRY_CAST(API_Param AS DATE) in
--       the 2026-12-16 capture), so no column is added to the table;
--     * WHERE dateFrequency = 'Daily': a guard; the table holds Daily only (O5).
--   Same column names, order and types: checked against the live view before the change
--   and again after it.
-- RE-RUNNABLE      Yes.
-- REVERT           2026-12-16_MakoGaslyticsViewsSmall_Revert.sql (verbatim 2026-12-16 text).
--                  ⚠ The reverted views INNER JOIN vendor.API_Info_Log, so they hide every
--                  row the merge wrote (API_Log_Id NULL); revert only before the switch, or
--                  together with a full rollback.
-- =====================================================================================

SET NOCOUNT ON;
GO

-- -------------------------------------------------------------------------------------
-- Preconditions: H1 has run, and both views still expose the 2026-12-16 shape.
-- -------------------------------------------------------------------------------------
DECLARE @Problems NVARCHAR(2000) = N'',
        @Bad      NVARCHAR(1000);

IF (COL_LENGTH(N'vendor.Gaslytics_14_Day_Ahead', N'ReportDate') IS NULL)
    BEGIN
        SET @Problems += N' vendor.Gaslytics_14_Day_Ahead has no ReportDate column: run H1 first.';
    END

DECLARE @Expect TABLE
(
    ViewName   SYSNAME  NOT NULL,
    Ord        INT      NOT NULL,
    ColumnName SYSNAME  NOT NULL,
    TypeName   SYSNAME  NOT NULL,
    MaxLength  SMALLINT NOT NULL
);

INSERT INTO @Expect (ViewName, Ord, ColumnName, TypeName, MaxLength)
    VALUES (N'vendor.v_Gaslytics_14_Day_Ahead',     1, N'Id',                N'int',      4),
           (N'vendor.v_Gaslytics_14_Day_Ahead',     2, N'ReportDate',        N'date',     3),
           (N'vendor.v_Gaslytics_14_Day_Ahead',     3, N'flowDate',          N'datetime', 8),
           (N'vendor.v_Gaslytics_14_Day_Ahead',     4, N'lastModifiedDate',  N'datetime', 8),
           (N'vendor.v_Gaslytics_14_Day_Ahead',     5, N'forecastDate',      N'date',     3),
           (N'vendor.v_Gaslytics_14_Day_Ahead',     6, N'dateFrequency',     N'nvarchar', 300),
           (N'vendor.v_Gaslytics_14_Day_Ahead',     7, N'dateFrequencyDesc', N'nvarchar', 300),
           (N'vendor.v_Gaslytics_14_Day_Ahead',     8, N'modelType',         N'nvarchar', 300),
           (N'vendor.v_Gaslytics_14_Day_Ahead',     9, N'marketType',        N'nvarchar', 300),
           (N'vendor.v_Gaslytics_14_Day_Ahead',    10, N'functionType',      N'nvarchar', 300),
           (N'vendor.v_Gaslytics_14_Day_Ahead',    11, N'pointOfView',       N'nvarchar', 300),
           (N'vendor.v_Gaslytics_14_Day_Ahead',    12, N'domain',            N'nvarchar', 300),
           (N'vendor.v_Gaslytics_14_Day_Ahead',    13, N'region',            N'nvarchar', 300),
           (N'vendor.v_Gaslytics_14_Day_Ahead',    14, N'subregion',         N'nvarchar', 300),
           (N'vendor.v_Gaslytics_14_Day_Ahead',    15, N'uom',               N'nvarchar', 300),
           (N'vendor.v_Gaslytics_14_Day_Ahead',    16, N'volume',            N'float',    8),
           (N'vendor.v_Gaslytics_Market_Balances',  1, N'Id',                N'int',      4),
           (N'vendor.v_Gaslytics_Market_Balances',  2, N'ReportDate',        N'date',     3),
           (N'vendor.v_Gaslytics_Market_Balances',  3, N'flowDate',          N'date',     3),
           (N'vendor.v_Gaslytics_Market_Balances',  4, N'lastModifiedDate',  N'datetime', 8),
           (N'vendor.v_Gaslytics_Market_Balances',  5, N'dateFrequency',     N'nvarchar', 300),
           (N'vendor.v_Gaslytics_Market_Balances',  6, N'dateFrequencyDesc', N'nvarchar', 300),
           (N'vendor.v_Gaslytics_Market_Balances',  7, N'domain',            N'nvarchar', 300),
           (N'vendor.v_Gaslytics_Market_Balances',  8, N'region',            N'nvarchar', 300),
           (N'vendor.v_Gaslytics_Market_Balances',  9, N'subregion',         N'nvarchar', 300),
           (N'vendor.v_Gaslytics_Market_Balances', 10, N'geographyType',     N'nvarchar', 300),
           (N'vendor.v_Gaslytics_Market_Balances', 11, N'geographyPov',      N'nvarchar', 300),
           (N'vendor.v_Gaslytics_Market_Balances', 12, N'concept',           N'nvarchar', 300),
           (N'vendor.v_Gaslytics_Market_Balances', 13, N'category',          N'nvarchar', 300),
           (N'vendor.v_Gaslytics_Market_Balances', 14, N'rowOrderRanking',   N'int',      4),
           (N'vendor.v_Gaslytics_Market_Balances', 15, N'uom',               N'nvarchar', 300),
           (N'vendor.v_Gaslytics_Market_Balances', 16, N'value',             N'float',    8);

SELECT @Bad = STRING_AGG(CONCAT(e.ViewName, N'#', e.Ord, N' ', e.ColumnName), N', ')
    FROM @Expect AS e
        LEFT JOIN sys.columns AS c
            ON  c.object_id = OBJECT_ID(e.ViewName)
            AND c.column_id = e.Ord
    WHERE c.column_id IS NULL
       OR c.name <> e.ColumnName
       OR TYPE_NAME(c.user_type_id) <> e.TypeName
       OR c.max_length <> e.MaxLength;

IF (@Bad IS NOT NULL
    OR EXISTS (
            SELECT 1
                FROM sys.columns AS c
                WHERE c.object_id IN (OBJECT_ID(N'vendor.v_Gaslytics_14_Day_Ahead'), OBJECT_ID(N'vendor.v_Gaslytics_Market_Balances'))
                  AND c.column_id > 16
        ))
    BEGIN
        SET @Problems += CONCAT(N' A view no longer has the 2026-12-16 shape: ', ISNULL(@Bad, N'extra columns'), N'.');
    END

IF (@Problems <> N'')
    BEGIN
        RAISERROR(N'H4a refused, no view changed:%s', 16, 1, @Problems);
        SET NOEXEC ON;
    END
GO

CREATE OR ALTER VIEW vendor.v_Gaslytics_14_Day_Ahead
AS
-- DLP 2026-12-16 (Gaslytics H4a): no vendor.API_Info_Log join; ReportDate is a table column
-- (= forecastDate). The table holds full vintages; the filter keeps the legacy 14 rows.
SELECT G.Id,
       G.ReportDate,
       G.flowDate,
       G.lastModifiedDate,
       G.forecastDate,
       G.dateFrequency,
       G.dateFrequencyDesc,
       G.modelType,
       G.marketType,
       G.functionType,
       G.pointOfView,
       G.domain,
       G.region,
       G.subregion,
       G.uom,
       G.volume
    FROM vendor.Gaslytics_14_Day_Ahead G
    WHERE G.subregion = N'Western'
      AND G.marketType = N'Forecast'
      AND G.modelType = N'Power';
GO

CREATE OR ALTER VIEW vendor.v_Gaslytics_Market_Balances
AS
-- DLP 2026-12-16 (Gaslytics H4a): no vendor.API_Info_Log join; ReportDate = flowDate (it
-- always was), same DATE type. Daily only, as the table has always held (O5).
SELECT G.Id,
       G.flowDate AS ReportDate,
       G.flowDate,
       G.lastModifiedDate,
       G.dateFrequency,
       G.dateFrequencyDesc,
       G.domain,
       G.region,
       G.subregion,
       G.geographyType,
       G.geographyPov,
       G.concept,
       G.category,
       G.rowOrderRanking,
       G.uom,
       G.value
    FROM vendor.Gaslytics_Market_Balances G
    WHERE G.dateFrequency = N'Daily';
GO

-- -------------------------------------------------------------------------------------
-- Post-check: the same 16 names, order and types.
-- -------------------------------------------------------------------------------------
DECLARE @Bad NVARCHAR(1000);

DECLARE @Expect TABLE
(
    ViewName   SYSNAME  NOT NULL,
    Ord        INT      NOT NULL,
    ColumnName SYSNAME  NOT NULL,
    TypeName   SYSNAME  NOT NULL,
    MaxLength  SMALLINT NOT NULL
);

INSERT INTO @Expect (ViewName, Ord, ColumnName, TypeName, MaxLength)
    VALUES (N'vendor.v_Gaslytics_14_Day_Ahead',     1, N'Id',                N'int',      4),
           (N'vendor.v_Gaslytics_14_Day_Ahead',     2, N'ReportDate',        N'date',     3),
           (N'vendor.v_Gaslytics_14_Day_Ahead',     3, N'flowDate',          N'datetime', 8),
           (N'vendor.v_Gaslytics_14_Day_Ahead',     4, N'lastModifiedDate',  N'datetime', 8),
           (N'vendor.v_Gaslytics_14_Day_Ahead',     5, N'forecastDate',      N'date',     3),
           (N'vendor.v_Gaslytics_14_Day_Ahead',     6, N'dateFrequency',     N'nvarchar', 300),
           (N'vendor.v_Gaslytics_14_Day_Ahead',     7, N'dateFrequencyDesc', N'nvarchar', 300),
           (N'vendor.v_Gaslytics_14_Day_Ahead',     8, N'modelType',         N'nvarchar', 300),
           (N'vendor.v_Gaslytics_14_Day_Ahead',     9, N'marketType',        N'nvarchar', 300),
           (N'vendor.v_Gaslytics_14_Day_Ahead',    10, N'functionType',      N'nvarchar', 300),
           (N'vendor.v_Gaslytics_14_Day_Ahead',    11, N'pointOfView',       N'nvarchar', 300),
           (N'vendor.v_Gaslytics_14_Day_Ahead',    12, N'domain',            N'nvarchar', 300),
           (N'vendor.v_Gaslytics_14_Day_Ahead',    13, N'region',            N'nvarchar', 300),
           (N'vendor.v_Gaslytics_14_Day_Ahead',    14, N'subregion',         N'nvarchar', 300),
           (N'vendor.v_Gaslytics_14_Day_Ahead',    15, N'uom',               N'nvarchar', 300),
           (N'vendor.v_Gaslytics_14_Day_Ahead',    16, N'volume',            N'float',    8),
           (N'vendor.v_Gaslytics_Market_Balances',  1, N'Id',                N'int',      4),
           (N'vendor.v_Gaslytics_Market_Balances',  2, N'ReportDate',        N'date',     3),
           (N'vendor.v_Gaslytics_Market_Balances',  3, N'flowDate',          N'date',     3),
           (N'vendor.v_Gaslytics_Market_Balances',  4, N'lastModifiedDate',  N'datetime', 8),
           (N'vendor.v_Gaslytics_Market_Balances',  5, N'dateFrequency',     N'nvarchar', 300),
           (N'vendor.v_Gaslytics_Market_Balances',  6, N'dateFrequencyDesc', N'nvarchar', 300),
           (N'vendor.v_Gaslytics_Market_Balances',  7, N'domain',            N'nvarchar', 300),
           (N'vendor.v_Gaslytics_Market_Balances',  8, N'region',            N'nvarchar', 300),
           (N'vendor.v_Gaslytics_Market_Balances',  9, N'subregion',         N'nvarchar', 300),
           (N'vendor.v_Gaslytics_Market_Balances', 10, N'geographyType',     N'nvarchar', 300),
           (N'vendor.v_Gaslytics_Market_Balances', 11, N'geographyPov',      N'nvarchar', 300),
           (N'vendor.v_Gaslytics_Market_Balances', 12, N'concept',           N'nvarchar', 300),
           (N'vendor.v_Gaslytics_Market_Balances', 13, N'category',          N'nvarchar', 300),
           (N'vendor.v_Gaslytics_Market_Balances', 14, N'rowOrderRanking',   N'int',      4),
           (N'vendor.v_Gaslytics_Market_Balances', 15, N'uom',               N'nvarchar', 300),
           (N'vendor.v_Gaslytics_Market_Balances', 16, N'value',             N'float',    8);

SELECT @Bad = STRING_AGG(CONCAT(e.ViewName, N'#', e.Ord, N' ', e.ColumnName), N', ')
    FROM @Expect AS e
        LEFT JOIN sys.columns AS c
            ON  c.object_id = OBJECT_ID(e.ViewName)
            AND c.column_id = e.Ord
    WHERE c.column_id IS NULL
       OR c.name <> e.ColumnName
       OR TYPE_NAME(c.user_type_id) <> e.TypeName
       OR c.max_length <> e.MaxLength;

IF (@Bad IS NOT NULL)
    BEGIN
        RAISERROR(N'H4a post-check FAILED: the new views changed a column (%s). Run 2026-12-16_MakoGaslyticsViewsSmall_Revert.sql.', 16, 1, @Bad);
    END
ELSE
    BEGIN
        PRINT N'H4a: both views re-defined; 16 columns each, names, order and types unchanged.';
    END
GO

SET NOEXEC OFF;
GO
