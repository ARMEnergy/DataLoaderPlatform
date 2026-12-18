USE [Mako];
GO

-- =====================================================================================
-- Gaslytics H4b - Mako: the two pipeline-flows views (design §8.6, O3)
--
-- WHERE IT RUNS    ARMH-OPSDB01 / Mako. 🔒 PROD write: owner only.
-- ORDER (§9)       Step 8.5, right after H2b (and H3): V2's readers move from the frozen V2
--                  table to the current V1 as soon as possible.
-- WHAT IT CHANGES  CREATE OR ALTER (permissions are kept) of
--   vendor.v_Gaslytics_Pipeline_Flows      still reads V1, same 38 columns; adds
--                                          flowDate <= today (O3: V1 now holds future flow
--                                          days, which the legacy never did).
--   vendor.v_Gaslytics_Pipeline_Flows_V2   RE-POINTED from V2 to V1, same 38 columns; its two
--                                          columns whose types differ in V1 are CAST back to
--                                          the view's current types (nominationCycle
--                                          NVARCHAR(10), locationTypeCode NVARCHAR(50)); the
--                                          other 36 already match. Same flowDate <= today.
--   "today" is CAST(GETDATE() AS DATE): the server clock is Central (as every house proc
--   assumes), and GETDATE() is a runtime constant - AT TIME ZONE would be evaluated per row
--   whenever a reader's plan cannot seek on flowDate.
--   Both views keep NOLOCK. The column names, order and types are checked against the
--   2026-12-16 shapes before the change and again after it.
-- RE-RUNNABLE      Yes.
-- REVERT           2026-12-16_MakoGaslyticsViewsPipelineFlows_Revert.sql (verbatim
--                  2026-12-16 text). ⚠ The reverted V2 view reads the frozen V2 table again,
--                  and the V1 view shows future flow days.
-- =====================================================================================

SET NOCOUNT ON;
GO

-- -------------------------------------------------------------------------------------
-- Preconditions: H2b has run; both views have their 2026-12-16 shapes.
-- -------------------------------------------------------------------------------------
DECLARE @Problems NVARCHAR(2000) = N'',
        @Bad      NVARCHAR(1000);

IF (COL_LENGTH(N'vendor.Gaslytics_Pipeline_Flows', N'dlp_last_update') IS NULL
    OR OBJECT_ID(N'vendor.Gaslytics_Pipeline_Flows_Old', N'U') IS NULL)
    BEGIN
        SET @Problems += N' V1 is not the rebuilt table yet (run H2b first).';
    END

DECLARE @Expect TABLE
(
    ViewName   SYSNAME  NOT NULL,
    Ord        INT      NOT NULL,
    ColumnName SYSNAME  NOT NULL,
    TypeName   SYSNAME  NOT NULL,
    MaxLength  SMALLINT NOT NULL,
    PRIMARY KEY (ViewName, Ord)
);

INSERT INTO @Expect (ViewName, Ord, ColumnName, TypeName, MaxLength)
    SELECT v.ViewName,
           c.Ord,
           c.ColumnName,
           c.TypeName,
           CASE
               WHEN v.ViewName = N'vendor.v_Gaslytics_Pipeline_Flows_V2' AND c.ColumnName = N'nominationCycle' THEN 20
               WHEN v.ViewName = N'vendor.v_Gaslytics_Pipeline_Flows_V2' AND c.ColumnName = N'locationTypeCode' THEN 100
               ELSE c.MaxLength
           END
        FROM (VALUES (N'vendor.v_Gaslytics_Pipeline_Flows'), (N'vendor.v_Gaslytics_Pipeline_Flows_V2')) AS v (ViewName)
            CROSS JOIN (
                VALUES ( 1, N'Id',                      N'int',      4),   ( 2, N'flowDate',             N'date',     3),
                       ( 3, N'lastModifiedDate',        N'datetime', 8),   ( 4, N'dateFrequency',        N'nvarchar', 300),
                       ( 5, N'dateFrequencyDesc',       N'nvarchar', 300), ( 6, N'nominationCycle',      N'nvarchar', 300),
                       ( 7, N'legacyPointLogicPointId', N'int',      4),   ( 8, N'legacyPointLogicLciId', N'nvarchar', 300),
                       ( 9, N'legacyBentekPointId',     N'int',      4),   (10, N'componentPointId',     N'nvarchar', 300),
                       (11, N'componentCreateDate',     N'datetime', 8),   (12, N'pipelineOperatorName', N'nvarchar', 300),
                       (13, N'pipelineName',            N'nvarchar', 300), (14, N'pointName',            N'nvarchar', 300),
                       (15, N'meterTypePrimary',        N'nvarchar', 300), (16, N'meterTypeSecondary',   N'nvarchar', 300),
                       (17, N'locationTypeCode',        N'nvarchar', 300), (18, N'locationDescription',  N'nvarchar', 300),
                       (19, N'flowDirection',           N'nvarchar', 300), (20, N'flowDirectionCode',    N'nvarchar', 300),
                       (21, N'zone',                    N'nvarchar', 300), (22, N'connectingParty',      N'nvarchar', 300),
                       (23, N'locProp',                 N'int',      4),   (24, N'pointIsActive',        N'nvarchar', 300),
                       (25, N'domain',                  N'nvarchar', 300), (26, N'region',               N'nvarchar', 300),
                       (27, N'subregion',               N'nvarchar', 300), (28, N'state',                N'nvarchar', 300),
                       (29, N'county',                  N'nvarchar', 300), (30, N'producingArea',        N'nvarchar', 300),
                       (31, N'latitude',                N'float',    8),   (32, N'longitude',            N'float',    8),
                       (33, N'designCapacity',          N'float',    8),   (34, N'uom',                  N'nvarchar', 300),
                       (35, N'operationalCapacity',     N'float',    8),   (36, N'scheduledVolume',      N'float',    8),
                       (37, N'utilization',             N'float',    8),   (38, N'bestAvailable',        N'bit',      1)
            ) AS c (Ord, ColumnName, TypeName, MaxLength);

SELECT @Bad = STRING_AGG(CONCAT(ISNULL(e.ViewName, a.ViewName), N'#', ISNULL(e.Ord, a.column_id), N' ', ISNULL(e.ColumnName, a.name)), N', ')
    FROM @Expect AS e
        FULL JOIN (
            SELECT x.ViewName, c.column_id, c.name, TYPE_NAME(c.user_type_id) AS TypeName, c.max_length
                FROM (VALUES (N'vendor.v_Gaslytics_Pipeline_Flows'), (N'vendor.v_Gaslytics_Pipeline_Flows_V2')) AS x (ViewName)
                    JOIN sys.columns AS c
                        ON c.object_id = OBJECT_ID(x.ViewName)
        ) AS a
            ON  a.ViewName = e.ViewName
            AND a.column_id = e.Ord
    WHERE e.Ord IS NULL
       OR a.column_id IS NULL
       OR a.name <> e.ColumnName
       OR a.TypeName <> e.TypeName
       OR a.max_length <> e.MaxLength;

IF (@Bad IS NOT NULL)
    BEGIN
        SET @Problems += CONCAT(N' A view differs from its 2026-12-16 shape: ', @Bad, N'.');
    END

IF (@Problems <> N'')
    BEGIN
        RAISERROR(N'H4b refused, no view changed:%s', 16, 1, @Problems);
        SET NOEXEC ON;
    END
GO

CREATE OR ALTER VIEW vendor.v_Gaslytics_Pipeline_Flows
AS
-- DLP 2026-12-16 (Gaslytics H4b): V1 is fed by Mako.DLP.merge_gaslytics and holds future
-- flow days; the view shows days up to today (Central server clock), as the legacy did.
SELECT Id,
       flowDate,
       lastModifiedDate,
       dateFrequency,
       dateFrequencyDesc,
       nominationCycle,
       legacyPointLogicPointId,
       legacyPointLogicLciId,
       legacyBentekPointId,
       componentPointId,
       componentCreateDate,
       pipelineOperatorName,
       pipelineName,
       pointName,
       meterTypePrimary,
       meterTypeSecondary,
       locationTypeCode,
       locationDescription,
       flowDirection,
       flowDirectionCode,
       zone,
       connectingParty,
       locProp,
       pointIsActive,
       domain,
       region,
       subregion,
       state,
       county,
       producingArea,
       latitude,
       longitude,
       designCapacity,
       uom,
       operationalCapacity,
       scheduledVolume,
       utilization,
       bestAvailable
    FROM vendor.Gaslytics_Pipeline_Flows WITH (NOLOCK)
    WHERE flowDate <= CAST(GETDATE() AS DATE);
GO

CREATE OR ALTER VIEW vendor.v_Gaslytics_Pipeline_Flows_V2
AS
-- DLP 2026-12-16 (Gaslytics H4b): re-pointed from vendor.Gaslytics_Pipeline_Flows_V2 (retired,
-- frozen at the switch) to V1. nominationCycle and locationTypeCode keep this view's types.
SELECT Id,
       flowDate,
       lastModifiedDate,
       dateFrequency,
       dateFrequencyDesc,
       CAST(nominationCycle AS NVARCHAR(10)) AS nominationCycle,
       legacyPointLogicPointId,
       legacyPointLogicLciId,
       legacyBentekPointId,
       componentPointId,
       componentCreateDate,
       pipelineOperatorName,
       pipelineName,
       pointName,
       meterTypePrimary,
       meterTypeSecondary,
       CAST(locationTypeCode AS NVARCHAR(50)) AS locationTypeCode,
       locationDescription,
       flowDirection,
       flowDirectionCode,
       zone,
       connectingParty,
       locProp,
       pointIsActive,
       domain,
       region,
       subregion,
       state,
       county,
       producingArea,
       latitude,
       longitude,
       designCapacity,
       uom,
       operationalCapacity,
       scheduledVolume,
       utilization,
       bestAvailable
    FROM vendor.Gaslytics_Pipeline_Flows WITH (NOLOCK)
    WHERE flowDate <= CAST(GETDATE() AS DATE);
GO

-- -------------------------------------------------------------------------------------
-- Post-check: both views keep their 38 names, order and types.
-- -------------------------------------------------------------------------------------
DECLARE @Bad NVARCHAR(1000);

DECLARE @Expect TABLE
(
    ViewName   SYSNAME  NOT NULL,
    Ord        INT      NOT NULL,
    ColumnName SYSNAME  NOT NULL,
    TypeName   SYSNAME  NOT NULL,
    MaxLength  SMALLINT NOT NULL,
    PRIMARY KEY (ViewName, Ord)
);

INSERT INTO @Expect (ViewName, Ord, ColumnName, TypeName, MaxLength)
    SELECT v.ViewName,
           c.Ord,
           c.ColumnName,
           c.TypeName,
           CASE
               WHEN v.ViewName = N'vendor.v_Gaslytics_Pipeline_Flows_V2' AND c.ColumnName = N'nominationCycle' THEN 20
               WHEN v.ViewName = N'vendor.v_Gaslytics_Pipeline_Flows_V2' AND c.ColumnName = N'locationTypeCode' THEN 100
               ELSE c.MaxLength
           END
        FROM (VALUES (N'vendor.v_Gaslytics_Pipeline_Flows'), (N'vendor.v_Gaslytics_Pipeline_Flows_V2')) AS v (ViewName)
            CROSS JOIN (
                VALUES ( 1, N'Id',                      N'int',      4),   ( 2, N'flowDate',             N'date',     3),
                       ( 3, N'lastModifiedDate',        N'datetime', 8),   ( 4, N'dateFrequency',        N'nvarchar', 300),
                       ( 5, N'dateFrequencyDesc',       N'nvarchar', 300), ( 6, N'nominationCycle',      N'nvarchar', 300),
                       ( 7, N'legacyPointLogicPointId', N'int',      4),   ( 8, N'legacyPointLogicLciId', N'nvarchar', 300),
                       ( 9, N'legacyBentekPointId',     N'int',      4),   (10, N'componentPointId',     N'nvarchar', 300),
                       (11, N'componentCreateDate',     N'datetime', 8),   (12, N'pipelineOperatorName', N'nvarchar', 300),
                       (13, N'pipelineName',            N'nvarchar', 300), (14, N'pointName',            N'nvarchar', 300),
                       (15, N'meterTypePrimary',        N'nvarchar', 300), (16, N'meterTypeSecondary',   N'nvarchar', 300),
                       (17, N'locationTypeCode',        N'nvarchar', 300), (18, N'locationDescription',  N'nvarchar', 300),
                       (19, N'flowDirection',           N'nvarchar', 300), (20, N'flowDirectionCode',    N'nvarchar', 300),
                       (21, N'zone',                    N'nvarchar', 300), (22, N'connectingParty',      N'nvarchar', 300),
                       (23, N'locProp',                 N'int',      4),   (24, N'pointIsActive',        N'nvarchar', 300),
                       (25, N'domain',                  N'nvarchar', 300), (26, N'region',               N'nvarchar', 300),
                       (27, N'subregion',               N'nvarchar', 300), (28, N'state',                N'nvarchar', 300),
                       (29, N'county',                  N'nvarchar', 300), (30, N'producingArea',        N'nvarchar', 300),
                       (31, N'latitude',                N'float',    8),   (32, N'longitude',            N'float',    8),
                       (33, N'designCapacity',          N'float',    8),   (34, N'uom',                  N'nvarchar', 300),
                       (35, N'operationalCapacity',     N'float',    8),   (36, N'scheduledVolume',      N'float',    8),
                       (37, N'utilization',             N'float',    8),   (38, N'bestAvailable',        N'bit',      1)
            ) AS c (Ord, ColumnName, TypeName, MaxLength);

SELECT @Bad = STRING_AGG(CONCAT(ISNULL(e.ViewName, a.ViewName), N'#', ISNULL(e.Ord, a.column_id), N' ', ISNULL(e.ColumnName, a.name)), N', ')
    FROM @Expect AS e
        FULL JOIN (
            SELECT x.ViewName, c.column_id, c.name, TYPE_NAME(c.user_type_id) AS TypeName, c.max_length
                FROM (VALUES (N'vendor.v_Gaslytics_Pipeline_Flows'), (N'vendor.v_Gaslytics_Pipeline_Flows_V2')) AS x (ViewName)
                    JOIN sys.columns AS c
                        ON c.object_id = OBJECT_ID(x.ViewName)
        ) AS a
            ON  a.ViewName = e.ViewName
            AND a.column_id = e.Ord
    WHERE e.Ord IS NULL
       OR a.column_id IS NULL
       OR a.name <> e.ColumnName
       OR a.TypeName <> e.TypeName
       OR a.max_length <> e.MaxLength;

IF (@Bad IS NOT NULL)
    BEGIN
        RAISERROR(N'H4b post-check FAILED: a view changed a column (%s). Run 2026-12-16_MakoGaslyticsViewsPipelineFlows_Revert.sql.', 16, 1, @Bad);
    END
ELSE
    BEGIN
        PRINT N'H4b: both pipeline-flows views now read V1 up to today; 38 columns each, names, order and types unchanged.';
    END
GO

SET NOEXEC OFF;
GO
