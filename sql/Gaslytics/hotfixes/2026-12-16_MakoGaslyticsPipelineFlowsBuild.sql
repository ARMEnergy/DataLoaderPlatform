USE [Mako];
GO

-- =====================================================================================
-- Gaslytics H2a - Mako: build vendor.Gaslytics_Pipeline_Flows_New (design §8.1 steps 1-2)
--
-- WHERE IT RUNS    ARMH-OPSDB01 / Mako. 🔒 PROD write: owner only, off-hours. Long-running
--                  and resumable: cancel at any time; each month is its own transaction.
-- ORDER (§9)       V1 part: step 6 (optional - V1 has been static since 2026-12-11) or 8.2.
--                  V2 part: step 8.2 ONLY - after API_Info 65 is IsActive = 0, so V2 has
--                  stopped changing. Then H2b (the swap).
-- SIZE             §12 item 14: ~20.8M + ~117M (V1 part) + ~78M (V2 part) rows, PAGE
--                  compressed, while V1 (126 GB) and V2 (56 GB) still exist. Check free
--                  space and log space first; @MaxMinutes splits the work across nights.
--
-- WHAT IT CHANGES  (nothing in V1, V2 or any view; the new table is invisible to readers)
--   * vendor.Gaslytics_Pipeline_Flows_New: V1's 53 columns, same names, order and types
--     (checked against the live catalog first), plus dlp_last_update DATETIME2(3),
--     update_timestamp DATETIME, IsDLP BIT. Id is an IDENTITY, not part of the key.
--     Clustered PK on the G2 key (flowDate, dateFrequency, nominationCycle, pipelineId,
--     componentPointId, locationTypeCode), key columns NOT NULL, DATA_COMPRESSION = PAGE
--     (O7), index on dlp_last_update. ⚠ CREATE prints warning 1945 (max key 1,207
--     bytes > 900): the key strings keep V1's NVARCHAR(150) so the views keep their types;
--     real keys are ~45 bytes.
--   * vendor.Gaslytics_Pipeline_Flows_BuildDay: one row per flow day built (source, chosen
--     snapshot, source/expected/actual rows) - the per-day counts H2b checks before it swaps.
--   * vendor.Gaslytics_Pipeline_Flows_BuildEvent: V1_PART_COMPLETE, V2_PART_COMPLETE (and
--     later SWAP, written by H2b; the drop scripts read it).
--   V1 PART  flowDate < 2025-01-03, from V1. Per day, the LATEST COMPLETE SNAPSHOT: the
--            highest API_Log_Id whose row count is >= 98% of that day's largest snapshot
--            (avoids D7 partial days and the ghosts a latest-row-per-key rule would keep);
--            then one row per G2 key, highest Id. This keeps the only rows the vendor no
--            longer serves: Daily 2021-06-15..2021-12-15, and V1's 2014-2020 month-start
--            aggregates (the fill reloads those too).
--   V2 PART  flowDate >= 2025-01-03, from V2 (already one row per key).
--   Both     rows with a NULL key column are skipped and counted (none seen on 7 sampled
--            days). Rows land with IsDLP = 0 and dlp_last_update NULL, so MAX() - the
--            merge watermark - ignores them. Every month verifies, inside its transaction,
--            that each day's rows in _New equal the distinct keys expected, or rolls back.
-- RE-RUNNABLE      Months already in BuildDay are skipped; a finished part is skipped.
--                  An applock stops two copies (or H2b) running at once.
-- REVERT           Nothing reads these tables before H2b. To discard the build:
--                  DROP TABLE vendor.Gaslytics_Pipeline_Flows_New,
--                  vendor.Gaslytics_Pipeline_Flows_BuildDay, vendor.Gaslytics_Pipeline_Flows_BuildEvent;
-- =====================================================================================

SET NOCOUNT ON;
GO

-- -------------------------------------------------------------------------------------
-- Preconditions, then the build applock (session-owned: it spans the batches below).
-- -------------------------------------------------------------------------------------
DECLARE @Problems  NVARCHAR(2000) = N'',
        @Bad       NVARCHAR(2000),
        @Lock      INT,
        @SampleDay DATE;

IF (OBJECT_ID(N'vendor.Gaslytics_Pipeline_Flows', N'U') IS NULL)
    BEGIN
        SET @Problems += N' vendor.Gaslytics_Pipeline_Flows (V1) does not exist.';
    END

IF (COL_LENGTH(N'vendor.Gaslytics_Pipeline_Flows', N'dlp_last_update') IS NOT NULL
    OR OBJECT_ID(N'vendor.Gaslytics_Pipeline_Flows_Old', N'U') IS NOT NULL)
    BEGIN
        SET @Problems += N' V1 is already the rebuilt table (H2b has run); there is nothing to build.';
    END

-- V1's columns as read from the live catalog on 2026-12-16 (§12a), in column order.
DECLARE @Expect TABLE
(
    Ord        INT      NOT NULL PRIMARY KEY,
    ColumnName SYSNAME  NOT NULL,
    TypeName   SYSNAME  NOT NULL,
    MaxLength  SMALLINT NOT NULL,
    V2Length   SMALLINT NOT NULL
);

INSERT INTO @Expect (Ord, ColumnName, TypeName, MaxLength, V2Length)
    VALUES ( 1, N'Id',                      N'int',      4,   4),
           ( 2, N'RecordDate',              N'datetime', 8,   8),
           ( 3, N'API_Log_Id',              N'int',      4,   4),
           ( 4, N'flowDate',                N'date',     3,   3),
           ( 5, N'lastModifiedDate',        N'datetime', 8,   8),
           ( 6, N'dateFrequency',           N'nvarchar', 300, 300),
           ( 7, N'dateFrequencyDesc',       N'nvarchar', 300, 300),
           ( 8, N'nominationCycle',         N'nvarchar', 300, 20),
           ( 9, N'legacyPointLogicPointId', N'int',      4,   4),
           (10, N'legacyPointLogicLciId',   N'nvarchar', 300, 300),
           (11, N'legacyBentekPointId',     N'int',      4,   4),
           (12, N'componentPointId',        N'nvarchar', 300, 300),
           (13, N'componentCreateDate',     N'datetime', 8,   8),
           (14, N'pipelineOperatorId',      N'nvarchar', 300, 300),
           (15, N'pipelineOperatorName',    N'nvarchar', 300, 300),
           (16, N'pipelineId',              N'int',      4,   4),
           (17, N'pipelineName',            N'nvarchar', 300, 300),
           (18, N'pointName',               N'nvarchar', 300, 300),
           (19, N'meterTypePrimary',        N'nvarchar', 300, 300),
           (20, N'meterTypeIdPrimary',      N'int',      4,   4),
           (21, N'meterTypeIdSecondary',    N'int',      4,   4),
           (22, N'meterTypeSecondary',      N'nvarchar', 300, 300),
           (23, N'locationTypeCode',        N'nvarchar', 300, 100),
           (24, N'locationDescription',     N'nvarchar', 300, 300),
           (25, N'locationTypeId',          N'int',      4,   4),
           (26, N'flowDirection',           N'nvarchar', 300, 300),
           (27, N'flowDirectionCode',       N'nvarchar', 300, 300),
           (28, N'flowDirectionId',         N'int',      4,   4),
           (29, N'zone',                    N'nvarchar', 300, 300),
           (30, N'companyId',               N'int',      4,   4),
           (31, N'connectingParty',         N'nvarchar', 300, 300),
           (32, N'locProp',                 N'int',      4,   4),
           (33, N'pointIsActive',           N'nvarchar', 300, 300),
           (34, N'domain',                  N'nvarchar', 300, 300),
           (35, N'domainId',                N'int',      4,   4),
           (36, N'regionId',                N'int',      4,   4),
           (37, N'region',                  N'nvarchar', 300, 300),
           (38, N'subregionId',             N'int',      4,   4),
           (39, N'subregion',               N'nvarchar', 300, 300),
           (40, N'stateId',                 N'int',      4,   4),
           (41, N'state',                   N'nvarchar', 300, 300),
           (42, N'countyId',                N'int',      4,   4),
           (43, N'county',                  N'nvarchar', 300, 300),
           (44, N'producingArea',           N'nvarchar', 300, 300),
           (45, N'producingAreaId',         N'int',      4,   4),
           (46, N'latitude',                N'float',    8,   8),
           (47, N'longitude',               N'float',    8,   8),
           (48, N'designCapacity',          N'float',    8,   8),
           (49, N'uom',                     N'nvarchar', 300, 300),
           (50, N'operationalCapacity',     N'float',    8,   8),
           (51, N'scheduledVolume',         N'float',    8,   8),
           (52, N'utilization',             N'float',    8,   8),
           (53, N'bestAvailable',           N'bit',      1,   1);

IF (@Problems = N'')
    BEGIN
        -- V1: names, order and types, exactly (_New is created with this list).
        SELECT @Bad = STRING_AGG(CONCAT(N'#', ISNULL(e.Ord, a.Ord), N' ', ISNULL(e.ColumnName, a.name)), N', ')
            FROM @Expect AS e
                FULL JOIN (
                    SELECT ROW_NUMBER() OVER (ORDER BY c.column_id) AS Ord,
                           c.name,
                           TYPE_NAME(c.user_type_id) AS TypeName,
                           c.max_length
                        FROM sys.columns AS c
                        WHERE c.object_id = OBJECT_ID(N'vendor.Gaslytics_Pipeline_Flows')
                ) AS a
                    ON a.Ord = e.Ord
            WHERE e.Ord IS NULL
               OR a.Ord IS NULL
               OR a.name <> e.ColumnName
               OR a.TypeName <> e.TypeName
               OR a.max_length <> e.MaxLength;

        IF (@Bad IS NOT NULL)
            BEGIN
                SET @Problems += CONCAT(N' V1 columns differ from the 2026-12-16 catalog (name/order/type): ', LEFT(@Bad, 600), N'.');
            END

        -- V2 (if it is still there): the same names and types, nominationCycle/locationTypeCode narrower.
        IF (OBJECT_ID(N'vendor.Gaslytics_Pipeline_Flows_V2', N'U') IS NOT NULL)
            BEGIN
                SET @Bad = NULL;

                SELECT @Bad = STRING_AGG(e.ColumnName, N', ')
                    FROM @Expect AS e
                        LEFT JOIN sys.columns AS c
                            ON  c.object_id = OBJECT_ID(N'vendor.Gaslytics_Pipeline_Flows_V2')
                            AND c.name = e.ColumnName
                    WHERE c.column_id IS NULL
                       OR TYPE_NAME(c.user_type_id) <> e.TypeName
                       OR c.max_length <> e.V2Length;

                IF (@Bad IS NOT NULL)
                    BEGIN
                        SET @Problems += CONCAT(N' V2 columns differ from the expected shape: ', LEFT(@Bad, 600), N'.');
                    END
            END
    END

IF (@Problems = N'')
    BEGIN
        EXEC @Lock = sp_getapplock @Resource = N'Mako.vendor.Gaslytics_Pipeline_Flows.Build', @LockMode = 'Exclusive',
                                   @LockOwner = 'Session', @LockTimeout = 0;

        IF (@Lock < 0)
            BEGIN
                SET @Problems += N' Another session holds the build lock (H2a or H2b is running).';
            END
    END

IF (@Problems <> N'')
    BEGIN
        RAISERROR(N'H2a refused, nothing changed:%s', 16, 1, @Problems);
        SET NOEXEC ON;
    END
ELSE
    BEGIN
        -- Informational: how V1 stores pointIsActive. Mako.DLP.merge_gaslytics writes
        -- N'True' / N'False' (H3 refuses if V1 holds any other spelling).
        SELECT @SampleDay = MAX(v.flowDate)
            FROM vendor.Gaslytics_Pipeline_Flows AS v
            WHERE v.flowDate < '2025-01-03';

        SELECT N'V1' AS SourceTable,
               @SampleDay AS SampleFlowDate,
               v.pointIsActive COLLATE Latin1_General_BIN2 AS pointIsActive,
               COUNT(*) AS RowsSeen
            FROM vendor.Gaslytics_Pipeline_Flows AS v
            WHERE v.flowDate = @SampleDay
            GROUP BY v.pointIsActive COLLATE Latin1_General_BIN2;
    END
GO

-- -------------------------------------------------------------------------------------
-- The new table and the two control tables.
-- -------------------------------------------------------------------------------------
IF (OBJECT_ID(N'vendor.Gaslytics_Pipeline_Flows_New', N'U') IS NULL)
    BEGIN
        CREATE TABLE vendor.Gaslytics_Pipeline_Flows_New
        (
            Id                      INT           IDENTITY(1, 1) NOT NULL,
            RecordDate              DATETIME      NOT NULL,
            API_Log_Id              INT           NULL,
            flowDate                DATE          NOT NULL,
            lastModifiedDate        DATETIME      NULL,
            dateFrequency           NVARCHAR(150) NOT NULL,
            dateFrequencyDesc       NVARCHAR(150) NULL,
            nominationCycle         NVARCHAR(150) NOT NULL,
            legacyPointLogicPointId INT           NULL,
            legacyPointLogicLciId   NVARCHAR(150) NULL,
            legacyBentekPointId     INT           NULL,
            componentPointId        NVARCHAR(150) NOT NULL,
            componentCreateDate     DATETIME      NULL,
            pipelineOperatorId      NVARCHAR(150) NULL,
            pipelineOperatorName    NVARCHAR(150) NULL,
            pipelineId              INT           NOT NULL,
            pipelineName            NVARCHAR(150) NULL,
            pointName               NVARCHAR(150) NULL,
            meterTypePrimary        NVARCHAR(150) NULL,
            meterTypeIdPrimary      INT           NULL,
            meterTypeIdSecondary    INT           NULL,
            meterTypeSecondary      NVARCHAR(150) NULL,
            locationTypeCode        NVARCHAR(150) NOT NULL,
            locationDescription     NVARCHAR(150) NULL,
            locationTypeId          INT           NULL,
            flowDirection           NVARCHAR(150) NULL,
            flowDirectionCode       NVARCHAR(150) NULL,
            flowDirectionId         INT           NULL,
            zone                    NVARCHAR(150) NULL,
            companyId               INT           NULL,
            connectingParty         NVARCHAR(150) NULL,
            locProp                 INT           NULL,
            pointIsActive           NVARCHAR(150) NULL,
            domain                  NVARCHAR(150) NULL,
            domainId                INT           NULL,
            regionId                INT           NULL,
            region                  NVARCHAR(150) NULL,
            subregionId             INT           NULL,
            subregion               NVARCHAR(150) NULL,
            stateId                 INT           NULL,
            state                   NVARCHAR(150) NULL,
            countyId                INT           NULL,
            county                  NVARCHAR(150) NULL,
            producingArea           NVARCHAR(150) NULL,
            producingAreaId         INT           NULL,
            latitude                FLOAT         NULL,
            longitude               FLOAT         NULL,
            designCapacity          FLOAT         NULL,
            uom                     NVARCHAR(150) NULL,
            operationalCapacity     FLOAT         NULL,
            scheduledVolume         FLOAT         NULL,
            utilization             FLOAT         NULL,
            bestAvailable           BIT           NULL,
            dlp_last_update     DATETIME2(3)  NULL,
            update_timestamp        DATETIME      NOT NULL CONSTRAINT DF_Gaslytics_Pipeline_Flows_update_timestamp DEFAULT (GETDATE()),
            IsDLP                   BIT           NULL CONSTRAINT DF_Gaslytics_Pipeline_Flows_IsDLP DEFAULT (0),
            -- Renamed to PK_Gaslytics_Pipeline_Flows by H2b, after V1's own PK is renamed away.
            CONSTRAINT PK_Gaslytics_Pipeline_Flows_New PRIMARY KEY CLUSTERED
                (flowDate, dateFrequency, nominationCycle, pipelineId, componentPointId, locationTypeCode)
        )
        WITH (DATA_COMPRESSION = PAGE);
    END
GO

IF (NOT EXISTS (
        SELECT 1
            FROM sys.indexes
            WHERE object_id = OBJECT_ID(N'vendor.Gaslytics_Pipeline_Flows_New')
              AND name = N'IX_Gaslytics_Pipeline_Flows_dlp_last_update'
    ))
    BEGIN
        -- Index names are per table, so this is already the final name.
        CREATE NONCLUSTERED INDEX IX_Gaslytics_Pipeline_Flows_dlp_last_update
            ON vendor.Gaslytics_Pipeline_Flows_New (dlp_last_update)
            WITH (DATA_COMPRESSION = PAGE);
    END
GO

IF (OBJECT_ID(N'vendor.Gaslytics_Pipeline_Flows_BuildDay', N'U') IS NULL)
    BEGIN
        CREATE TABLE vendor.Gaslytics_Pipeline_Flows_BuildDay
        (
            flowDate      DATE         NOT NULL,
            Source        CHAR(2)      NOT NULL,   -- V1 | V2
            ChosenLogId   INT          NULL,       -- V1 part: the snapshot taken
            SnapshotCount INT          NULL,       -- V1 part: snapshots the day had
            SourceRows    BIGINT       NOT NULL,   -- rows of the chosen snapshot (V1) or of V2
            NullKeyRows   BIGINT       NOT NULL,   -- skipped: a G2 key column was NULL
            ExpectedRows  BIGINT       NOT NULL,   -- distinct non-NULL G2 keys
            ActualRows    BIGINT       NOT NULL,   -- rows in _New, counted in the same transaction
            BuiltAtUtc    DATETIME2(3) NOT NULL CONSTRAINT DF_Gaslytics_Pipeline_Flows_BuildDay_BuiltAtUtc DEFAULT (SYSUTCDATETIME()),
            CONSTRAINT PK_Gaslytics_Pipeline_Flows_BuildDay PRIMARY KEY CLUSTERED (flowDate)
        );
    END
GO

IF (OBJECT_ID(N'vendor.Gaslytics_Pipeline_Flows_BuildEvent', N'U') IS NULL)
    BEGIN
        CREATE TABLE vendor.Gaslytics_Pipeline_Flows_BuildEvent
        (
            EventName  VARCHAR(30)    NOT NULL,
            EventAtUtc DATETIME2(3)   NOT NULL CONSTRAINT DF_Gaslytics_Pipeline_Flows_BuildEvent_EventAtUtc DEFAULT (SYSUTCDATETIME()),
            Detail     NVARCHAR(1000) NULL,
            CONSTRAINT PK_Gaslytics_Pipeline_Flows_BuildEvent PRIMARY KEY CLUSTERED (EventName)
        );
    END
GO

-- -------------------------------------------------------------------------------------
-- V1 PART: flowDate < 2025-01-03, latest complete snapshot per day, one month per
-- transaction. Re-run to resume; finished months are skipped.
-- -------------------------------------------------------------------------------------
SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @RunV1Part         BIT          = 1,      -- 0 = skip this part on this run
        @MaxMinutes        INT          = NULL,   -- stop starting new months after this; NULL = no limit
        @SnapshotThreshold DECIMAL(5,4) = 0.98;   -- §8.1: >= 98% of the day's largest snapshot

DECLARE @Cutoff    DATE         = '2025-01-03',
        @Started   DATETIME2(0) = SYSDATETIME(),
        @FirstDay  DATE,
        @Month     DATE,
        @MonthEnd  DATE,
        @LastMonth DATE         = '2025-01-01',
        @Inserted  BIGINT,
        @Expected  BIGINT,
        @Built     INT          = 0,
        @Mismatch  NVARCHAR(1000),
        @Msg       NVARCHAR(2048);

DECLARE @Snap TABLE (flowDate DATE NOT NULL, API_Log_Id INT NOT NULL, SnapRows BIGINT NOT NULL, PRIMARY KEY (flowDate, API_Log_Id));
DECLARE @Days TABLE (flowDate DATE NOT NULL PRIMARY KEY, ChosenLogId INT NOT NULL, SnapshotCount INT NOT NULL);
DECLARE @Exp TABLE (flowDate DATE NOT NULL PRIMARY KEY, SourceRows BIGINT NOT NULL, NullKeyRows BIGINT NOT NULL, ExpectedRows BIGINT NOT NULL);

BEGIN TRY
    IF (@RunV1Part = 0)
        BEGIN
            PRINT N'H2a V1 part: skipped (@RunV1Part = 0).';
        END
    ELSE IF (EXISTS (
            SELECT 1
                FROM vendor.Gaslytics_Pipeline_Flows_BuildEvent
                WHERE EventName = 'V1_PART_COMPLETE'
        ))
        BEGIN
            PRINT N'H2a V1 part: already complete.';
        END
    ELSE
        BEGIN
            SELECT @FirstDay = MIN(v.flowDate)
                FROM vendor.Gaslytics_Pipeline_Flows AS v;

            SET @Month = DATEFROMPARTS(YEAR(@FirstDay), MONTH(@FirstDay), 1);

            WHILE (@Month <= @LastMonth
                   AND (@MaxMinutes IS NULL OR DATEDIFF(MINUTE, @Started, SYSDATETIME()) < @MaxMinutes))
                BEGIN
                    SET @MonthEnd = CASE
                                        WHEN DATEADD(MONTH, 1, @Month) > @Cutoff THEN @Cutoff
                                        ELSE DATEADD(MONTH, 1, @Month)
                                    END;

                    IF (NOT EXISTS (
                            SELECT 1
                                FROM vendor.Gaslytics_Pipeline_Flows_BuildDay
                                WHERE flowDate >= @Month
                                  AND flowDate < @MonthEnd
                        ))
                        BEGIN
                            DELETE FROM @Snap;
                            DELETE FROM @Days;
                            DELETE FROM @Exp;

                            -- Snapshot sizes for every day of the month.
                            INSERT INTO @Snap (flowDate, API_Log_Id, SnapRows)
                                SELECT v.flowDate, v.API_Log_Id, COUNT_BIG(*)
                                    FROM vendor.Gaslytics_Pipeline_Flows AS v
                                    WHERE v.flowDate >= @Month
                                      AND v.flowDate < @MonthEnd
                                    GROUP BY v.flowDate, v.API_Log_Id;

                            -- Per day: the highest log id whose snapshot is >= 98% of the largest.
                            INSERT INTO @Days (flowDate, ChosenLogId, SnapshotCount)
                                SELECT s.flowDate,
                                       MAX(CASE WHEN s.SnapRows >= @SnapshotThreshold * m.MaxRows THEN s.API_Log_Id END),
                                       COUNT(*)
                                    FROM @Snap AS s
                                        JOIN (
                                            SELECT x.flowDate, MAX(x.SnapRows) AS MaxRows
                                                FROM @Snap AS x
                                                GROUP BY x.flowDate
                                        ) AS m
                                            ON m.flowDate = s.flowDate
                                    GROUP BY s.flowDate;

                            IF (EXISTS (
                                    SELECT 1
                                        FROM @Days
                                ))
                                BEGIN
                                    BEGIN TRANSACTION;

                                    -- Expected: distinct non-NULL G2 keys in the chosen snapshots.
                                    INSERT INTO @Exp (flowDate, SourceRows, NullKeyRows, ExpectedRows)
                                        SELECT x.flowDate,
                                               COUNT_BIG(*),
                                               SUM(CAST(x.NullKey AS BIGINT)),
                                               SUM(CASE WHEN x.NullKey = 0 AND x.rn = 1 THEN CAST(1 AS BIGINT) ELSE 0 END)
                                            FROM (
                                                SELECT v.flowDate,
                                                       CASE
                                                           WHEN v.dateFrequency IS NULL OR v.nominationCycle IS NULL OR v.pipelineId IS NULL
                                                             OR v.componentPointId IS NULL OR v.locationTypeCode IS NULL THEN 1
                                                           ELSE 0
                                                       END AS NullKey,
                                                       ROW_NUMBER() OVER (PARTITION BY v.flowDate, v.dateFrequency, v.nominationCycle, v.pipelineId,
                                                                                       v.componentPointId, v.locationTypeCode
                                                                          ORDER BY v.Id DESC) AS rn
                                                    FROM vendor.Gaslytics_Pipeline_Flows AS v
                                                        JOIN @Days AS d
                                                            ON  d.flowDate = v.flowDate
                                                            AND d.ChosenLogId = v.API_Log_Id
                                            ) AS x
                                            GROUP BY x.flowDate;

                                    INSERT INTO vendor.Gaslytics_Pipeline_Flows_New
                                    (
                                        RecordDate, API_Log_Id, flowDate, lastModifiedDate, dateFrequency, dateFrequencyDesc, nominationCycle,
                                        legacyPointLogicPointId, legacyPointLogicLciId, legacyBentekPointId, componentPointId, componentCreateDate,
                                        pipelineOperatorId, pipelineOperatorName, pipelineId, pipelineName, pointName, meterTypePrimary,
                                        meterTypeIdPrimary, meterTypeIdSecondary, meterTypeSecondary, locationTypeCode, locationDescription,
                                        locationTypeId, flowDirection, flowDirectionCode, flowDirectionId, zone, companyId, connectingParty,
                                        locProp, pointIsActive, domain, domainId, regionId, region, subregionId, subregion, stateId, state,
                                        countyId, county, producingArea, producingAreaId, latitude, longitude, designCapacity, uom,
                                        operationalCapacity, scheduledVolume, utilization, bestAvailable,
                                        dlp_last_update, IsDLP
                                    )
                                        SELECT x.RecordDate, x.API_Log_Id, x.flowDate, x.lastModifiedDate, x.dateFrequency, x.dateFrequencyDesc, x.nominationCycle,
                                               x.legacyPointLogicPointId, x.legacyPointLogicLciId, x.legacyBentekPointId, x.componentPointId, x.componentCreateDate,
                                               x.pipelineOperatorId, x.pipelineOperatorName, x.pipelineId, x.pipelineName, x.pointName, x.meterTypePrimary,
                                               x.meterTypeIdPrimary, x.meterTypeIdSecondary, x.meterTypeSecondary, x.locationTypeCode, x.locationDescription,
                                               x.locationTypeId, x.flowDirection, x.flowDirectionCode, x.flowDirectionId, x.zone, x.companyId, x.connectingParty,
                                               x.locProp, x.pointIsActive, x.domain, x.domainId, x.regionId, x.region, x.subregionId, x.subregion, x.stateId, x.state,
                                               x.countyId, x.county, x.producingArea, x.producingAreaId, x.latitude, x.longitude, x.designCapacity, x.uom,
                                               x.operationalCapacity, x.scheduledVolume, x.utilization, x.bestAvailable,
                                               NULL, 0
                                            FROM (
                                                SELECT v.*,
                                                       ROW_NUMBER() OVER (PARTITION BY v.flowDate, v.dateFrequency, v.nominationCycle, v.pipelineId,
                                                                                       v.componentPointId, v.locationTypeCode
                                                                          ORDER BY v.Id DESC) AS rn
                                                    FROM vendor.Gaslytics_Pipeline_Flows AS v
                                                        JOIN @Days AS d
                                                            ON  d.flowDate = v.flowDate
                                                            AND d.ChosenLogId = v.API_Log_Id
                                                    WHERE v.dateFrequency IS NOT NULL
                                                      AND v.nominationCycle IS NOT NULL
                                                      AND v.pipelineId IS NOT NULL
                                                      AND v.componentPointId IS NOT NULL
                                                      AND v.locationTypeCode IS NOT NULL
                                            ) AS x
                                            WHERE x.rn = 1
                                              AND NOT EXISTS (
                                                    SELECT 1
                                                        FROM vendor.Gaslytics_Pipeline_Flows_New AS n
                                                        WHERE n.flowDate = x.flowDate
                                                          AND n.dateFrequency = x.dateFrequency
                                                          AND n.nominationCycle = x.nominationCycle
                                                          AND n.pipelineId = x.pipelineId
                                                          AND n.componentPointId = x.componentPointId
                                                          AND n.locationTypeCode = x.locationTypeCode
                                                  );

                                    SET @Inserted = @@ROWCOUNT;

                                    -- Per-day verification, inside the month's transaction.
                                    SET @Mismatch = NULL;

                                    SELECT @Mismatch = STRING_AGG(CONCAT(CONVERT(CHAR(10), y.flowDate, 23), N' expected ', y.ExpectedRows, N' got ', y.ActualRows), N'; ')
                                        FROM (
                                            SELECT TOP (10) e.flowDate, e.ExpectedRows, ISNULL(a.ActualRows, 0) AS ActualRows
                                                FROM @Exp AS e
                                                    LEFT JOIN (
                                                        SELECT n.flowDate, COUNT_BIG(*) AS ActualRows
                                                            FROM vendor.Gaslytics_Pipeline_Flows_New AS n
                                                            WHERE n.flowDate >= @Month
                                                              AND n.flowDate < @MonthEnd
                                                            GROUP BY n.flowDate
                                                    ) AS a
                                                        ON a.flowDate = e.flowDate
                                                WHERE e.ExpectedRows <> ISNULL(a.ActualRows, 0)
                                                ORDER BY e.flowDate
                                        ) AS y;

                                    IF (@Mismatch IS NOT NULL)
                                        BEGIN
                                            ROLLBACK TRANSACTION;
                                            SET @Msg = CONCAT(N'H2a V1 part: month ', CONVERT(CHAR(7), @Month, 23), N' failed its per-day check (', @Mismatch, N'). Rolled back.');
                                            THROW 51630, @Msg, 1;
                                        END

                                    INSERT INTO vendor.Gaslytics_Pipeline_Flows_BuildDay
                                        (flowDate, Source, ChosenLogId, SnapshotCount, SourceRows, NullKeyRows, ExpectedRows, ActualRows)
                                        SELECT e.flowDate, 'V1', d.ChosenLogId, d.SnapshotCount, e.SourceRows, e.NullKeyRows, e.ExpectedRows, e.ExpectedRows
                                            FROM @Exp AS e
                                                JOIN @Days AS d
                                                    ON d.flowDate = e.flowDate;

                                    COMMIT TRANSACTION;

                                    SELECT @Expected = SUM(e.ExpectedRows)
                                        FROM @Exp AS e;

                                    SET @Built += 1;
                                    SET @Msg = CONCAT(N'H2a V1 part: ', CONVERT(CHAR(7), @Month, 23), N' built, ', @Inserted, N' row(s) inserted, ',
                                                      @Expected, N' expected.');
                                    RAISERROR(@Msg, 0, 1) WITH NOWAIT;
                                END
                        END

                    SET @Month = DATEADD(MONTH, 1, @Month);
                END

            IF (@Month > @LastMonth)
                BEGIN
                    INSERT INTO vendor.Gaslytics_Pipeline_Flows_BuildEvent (EventName, Detail)
                        VALUES ('V1_PART_COMPLETE', CONCAT(N'flowDate < 2025-01-03 from V1; ', @Built, N' month(s) built in the final run.'));

                    PRINT N'H2a V1 part: COMPLETE.';
                END
            ELSE
                BEGIN
                    PRINT CONCAT(N'H2a V1 part: stopped at the ', @MaxMinutes, N'-minute budget before ', CONVERT(CHAR(7), @Month, 23), N'; re-run to resume.');
                END
        END
END TRY
BEGIN CATCH
    DECLARE @Err NVARCHAR(2048) = CONCAT(N'H2a V1 part FAILED (Msg ', ERROR_NUMBER(), N'): ', ERROR_MESSAGE());

    IF (XACT_STATE() <> 0)
        BEGIN
            ROLLBACK TRANSACTION;
        END

    IF (APPLOCK_MODE(N'public', N'Mako.vendor.Gaslytics_Pipeline_Flows.Build', N'Session') <> N'NoLock')
        BEGIN
            EXEC sp_releaseapplock @Resource = N'Mako.vendor.Gaslytics_Pipeline_Flows.Build', @LockOwner = 'Session';
        END

    -- Raise, THEN stop: statements after SET NOEXEC ON do not execute, so it comes last.
    -- The V2 part and the summary do not run after a failure.
    RAISERROR(N'%s', 16, 1, @Err);
    SET NOEXEC ON;
END CATCH
GO

-- -------------------------------------------------------------------------------------
-- V2 PART: flowDate >= 2025-01-03, from V2. Runs only once the legacy row 65 is inactive
-- and V2 has not been written for 30 minutes.
-- -------------------------------------------------------------------------------------
SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @RunV2Part  BIT = 1,      -- 0 = skip this part on this run
        @MaxMinutes INT = NULL;   -- stop starting new months after this; NULL = no limit

DECLARE @Cutoff     DATE         = '2025-01-03',
        @Started    DATETIME2(0) = SYSDATETIME(),
        @FirstDay   DATE,
        @LastDay    DATE,
        @Month      DATE,
        @MonthEnd   DATE,
        @LastMonth  DATE,
        @LastWrite  DATETIME,
        @Inserted   BIGINT,
        @Expected   BIGINT,
        @Built      INT          = 0,
        @Mismatch   NVARCHAR(1000),
        @Msg        NVARCHAR(2048);

DECLARE @Exp TABLE (flowDate DATE NOT NULL PRIMARY KEY, SourceRows BIGINT NOT NULL, NullKeyRows BIGINT NOT NULL, ExpectedRows BIGINT NOT NULL);

BEGIN TRY
    SELECT @LastWrite = MAX(u.last_user_update)
        FROM sys.dm_db_index_usage_stats AS u
        WHERE u.database_id = DB_ID()
          AND u.object_id = OBJECT_ID(N'vendor.Gaslytics_Pipeline_Flows_V2');

    IF (@RunV2Part = 0)
        BEGIN
            PRINT N'H2a V2 part: skipped (@RunV2Part = 0).';
        END
    ELSE IF (EXISTS (
            SELECT 1
                FROM vendor.Gaslytics_Pipeline_Flows_BuildEvent
                WHERE EventName = 'V2_PART_COMPLETE'
        ))
        BEGIN
            PRINT N'H2a V2 part: already complete.';
        END
    ELSE IF (OBJECT_ID(N'vendor.Gaslytics_Pipeline_Flows_V2', N'U') IS NULL)
        BEGIN
            PRINT N'H2a V2 part: SKIPPED - vendor.Gaslytics_Pipeline_Flows_V2 does not exist.';
        END
    ELSE IF (EXISTS (
            SELECT 1
                FROM vendor.API_Info
                WHERE Id = 65
                  AND ISNULL(IsActive, 0) = 1
        ))
        BEGIN
            PRINT N'H2a V2 part: SKIPPED - vendor.API_Info Id 65 is still active, so V2 is still changing. Set it inactive (§9 step 8.1) and re-run.';
        END
    ELSE IF (@LastWrite > DATEADD(MINUTE, -30, GETDATE()))
        BEGIN
            PRINT CONCAT(N'H2a V2 part: SKIPPED - V2 was written at ', CONVERT(CHAR(19), @LastWrite, 120),
                         N'; a legacy pass may still be running. Re-run 30 minutes after the last write.');
        END
    ELSE
        BEGIN
            SELECT @FirstDay = MIN(v.flowDate)
                FROM vendor.Gaslytics_Pipeline_Flows_V2 AS v
                WHERE v.flowDate >= @Cutoff;

            SELECT @LastDay = MAX(v.flowDate)
                FROM vendor.Gaslytics_Pipeline_Flows_V2 AS v;

            SET @Month = DATEFROMPARTS(YEAR(@FirstDay), MONTH(@FirstDay), 1);
            SET @LastMonth = DATEFROMPARTS(YEAR(@LastDay), MONTH(@LastDay), 1);

            WHILE (@Month <= @LastMonth
                   AND (@MaxMinutes IS NULL OR DATEDIFF(MINUTE, @Started, SYSDATETIME()) < @MaxMinutes))
                BEGIN
                    SET @MonthEnd = DATEADD(MONTH, 1, @Month);

                    IF (NOT EXISTS (
                            SELECT 1
                                FROM vendor.Gaslytics_Pipeline_Flows_BuildDay
                                WHERE flowDate >= @Month
                                  AND flowDate < @MonthEnd
                        ))
                        BEGIN
                            DELETE FROM @Exp;

                            BEGIN TRANSACTION;

                            INSERT INTO @Exp (flowDate, SourceRows, NullKeyRows, ExpectedRows)
                                SELECT x.flowDate,
                                       COUNT_BIG(*),
                                       SUM(CAST(x.NullKey AS BIGINT)),
                                       SUM(CASE WHEN x.NullKey = 0 AND x.rn = 1 THEN CAST(1 AS BIGINT) ELSE 0 END)
                                    FROM (
                                        SELECT v.flowDate,
                                               CASE
                                                   WHEN v.dateFrequency IS NULL OR v.nominationCycle IS NULL OR v.pipelineId IS NULL
                                                     OR v.componentPointId IS NULL OR v.locationTypeCode IS NULL THEN 1
                                                   ELSE 0
                                               END AS NullKey,
                                               ROW_NUMBER() OVER (PARTITION BY v.flowDate, v.dateFrequency, v.nominationCycle, v.pipelineId,
                                                                               v.componentPointId, v.locationTypeCode
                                                                  ORDER BY v.Id DESC) AS rn
                                            FROM vendor.Gaslytics_Pipeline_Flows_V2 AS v
                                            WHERE v.flowDate >= @Month
                                              AND v.flowDate < @MonthEnd
                                              AND v.flowDate >= @Cutoff
                                    ) AS x
                                    GROUP BY x.flowDate;

                            INSERT INTO vendor.Gaslytics_Pipeline_Flows_New
                            (
                                RecordDate, API_Log_Id, flowDate, lastModifiedDate, dateFrequency, dateFrequencyDesc, nominationCycle,
                                legacyPointLogicPointId, legacyPointLogicLciId, legacyBentekPointId, componentPointId, componentCreateDate,
                                pipelineOperatorId, pipelineOperatorName, pipelineId, pipelineName, pointName, meterTypePrimary,
                                meterTypeIdPrimary, meterTypeIdSecondary, meterTypeSecondary, locationTypeCode, locationDescription,
                                locationTypeId, flowDirection, flowDirectionCode, flowDirectionId, zone, companyId, connectingParty,
                                locProp, pointIsActive, domain, domainId, regionId, region, subregionId, subregion, stateId, state,
                                countyId, county, producingArea, producingAreaId, latitude, longitude, designCapacity, uom,
                                operationalCapacity, scheduledVolume, utilization, bestAvailable,
                                dlp_last_update, IsDLP
                            )
                                SELECT x.RecordDate, x.API_Log_Id, x.flowDate, x.lastModifiedDate, x.dateFrequency, x.dateFrequencyDesc, x.nominationCycle,
                                       x.legacyPointLogicPointId, x.legacyPointLogicLciId, x.legacyBentekPointId, x.componentPointId, x.componentCreateDate,
                                       x.pipelineOperatorId, x.pipelineOperatorName, x.pipelineId, x.pipelineName, x.pointName, x.meterTypePrimary,
                                       x.meterTypeIdPrimary, x.meterTypeIdSecondary, x.meterTypeSecondary, x.locationTypeCode, x.locationDescription,
                                       x.locationTypeId, x.flowDirection, x.flowDirectionCode, x.flowDirectionId, x.zone, x.companyId, x.connectingParty,
                                       x.locProp, x.pointIsActive, x.domain, x.domainId, x.regionId, x.region, x.subregionId, x.subregion, x.stateId, x.state,
                                       x.countyId, x.county, x.producingArea, x.producingAreaId, x.latitude, x.longitude, x.designCapacity, x.uom,
                                       x.operationalCapacity, x.scheduledVolume, x.utilization, x.bestAvailable,
                                       NULL, 0
                                    FROM (
                                        SELECT v.*,
                                               ROW_NUMBER() OVER (PARTITION BY v.flowDate, v.dateFrequency, v.nominationCycle, v.pipelineId,
                                                                               v.componentPointId, v.locationTypeCode
                                                                  ORDER BY v.Id DESC) AS rn
                                            FROM vendor.Gaslytics_Pipeline_Flows_V2 AS v
                                            WHERE v.flowDate >= @Month
                                              AND v.flowDate < @MonthEnd
                                              AND v.flowDate >= @Cutoff
                                              AND v.dateFrequency IS NOT NULL
                                              AND v.nominationCycle IS NOT NULL
                                              AND v.pipelineId IS NOT NULL
                                              AND v.componentPointId IS NOT NULL
                                              AND v.locationTypeCode IS NOT NULL
                                    ) AS x
                                    WHERE x.rn = 1
                                      AND NOT EXISTS (
                                            SELECT 1
                                                FROM vendor.Gaslytics_Pipeline_Flows_New AS n
                                                WHERE n.flowDate = x.flowDate
                                                  AND n.dateFrequency = x.dateFrequency
                                                  AND n.nominationCycle = x.nominationCycle
                                                  AND n.pipelineId = x.pipelineId
                                                  AND n.componentPointId = x.componentPointId
                                                  AND n.locationTypeCode = x.locationTypeCode
                                          );

                            SET @Inserted = @@ROWCOUNT;

                            SET @Mismatch = NULL;

                            SELECT @Mismatch = STRING_AGG(CONCAT(CONVERT(CHAR(10), y.flowDate, 23), N' expected ', y.ExpectedRows, N' got ', y.ActualRows), N'; ')
                                FROM (
                                    SELECT TOP (10) e.flowDate, e.ExpectedRows, ISNULL(a.ActualRows, 0) AS ActualRows
                                        FROM @Exp AS e
                                            LEFT JOIN (
                                                SELECT n.flowDate, COUNT_BIG(*) AS ActualRows
                                                    FROM vendor.Gaslytics_Pipeline_Flows_New AS n
                                                    WHERE n.flowDate >= @Month
                                                      AND n.flowDate < @MonthEnd
                                                    GROUP BY n.flowDate
                                            ) AS a
                                                ON a.flowDate = e.flowDate
                                        WHERE e.ExpectedRows <> ISNULL(a.ActualRows, 0)
                                        ORDER BY e.flowDate
                                ) AS y;

                            IF (@Mismatch IS NOT NULL)
                                BEGIN
                                    ROLLBACK TRANSACTION;
                                    SET @Msg = CONCAT(N'H2a V2 part: month ', CONVERT(CHAR(7), @Month, 23), N' failed its per-day check (', @Mismatch, N'). Rolled back.');
                                    THROW 51631, @Msg, 1;
                                END

                            INSERT INTO vendor.Gaslytics_Pipeline_Flows_BuildDay
                                (flowDate, Source, ChosenLogId, SnapshotCount, SourceRows, NullKeyRows, ExpectedRows, ActualRows)
                                SELECT e.flowDate, 'V2', NULL, NULL, e.SourceRows, e.NullKeyRows, e.ExpectedRows, e.ExpectedRows
                                    FROM @Exp AS e;

                            COMMIT TRANSACTION;

                            SELECT @Expected = SUM(e.ExpectedRows)
                                FROM @Exp AS e;

                            SET @Built += 1;
                            SET @Msg = CONCAT(N'H2a V2 part: ', CONVERT(CHAR(7), @Month, 23), N' built, ', @Inserted, N' row(s) inserted, ',
                                              ISNULL(@Expected, 0), N' expected.');
                            RAISERROR(@Msg, 0, 1) WITH NOWAIT;
                        END

                    SET @Month = DATEADD(MONTH, 1, @Month);
                END

            IF (@Month > @LastMonth)
                BEGIN
                    INSERT INTO vendor.Gaslytics_Pipeline_Flows_BuildEvent (EventName, Detail)
                        VALUES ('V2_PART_COMPLETE', CONCAT(N'flowDate ', CONVERT(CHAR(10), @FirstDay, 23), N'..', CONVERT(CHAR(10), @LastDay, 23),
                                                           N' from V2; V2 last written ', ISNULL(CONVERT(CHAR(19), @LastWrite, 120), N'(unknown since restart)'),
                                                           N'; ', @Built, N' month(s) built in the final run.'));

                    PRINT N'H2a V2 part: COMPLETE.';
                END
            ELSE
                BEGIN
                    PRINT CONCAT(N'H2a V2 part: stopped at the ', @MaxMinutes, N'-minute budget before ', CONVERT(CHAR(7), @Month, 23), N'; re-run to resume.');
                END
        END
END TRY
BEGIN CATCH
    DECLARE @Err NVARCHAR(2048) = CONCAT(N'H2a V2 part FAILED (Msg ', ERROR_NUMBER(), N'): ', ERROR_MESSAGE());

    IF (XACT_STATE() <> 0)
        BEGIN
            ROLLBACK TRANSACTION;
        END

    IF (APPLOCK_MODE(N'public', N'Mako.vendor.Gaslytics_Pipeline_Flows.Build', N'Session') <> N'NoLock')
        BEGIN
            EXEC sp_releaseapplock @Resource = N'Mako.vendor.Gaslytics_Pipeline_Flows.Build', @LockOwner = 'Session';
        END

    RAISERROR(N'%s', 16, 1, @Err);
    SET NOEXEC ON;
END CATCH
GO

-- -------------------------------------------------------------------------------------
-- Summary, and release the build lock.
-- -------------------------------------------------------------------------------------
SET NOCOUNT ON;

SELECT b.Source,
       COUNT(*) AS DaysBuilt,
       MIN(b.flowDate) AS FirstDay,
       MAX(b.flowDate) AS LastDay,
       SUM(b.ExpectedRows) AS ExpectedRows,
       SUM(b.NullKeyRows) AS SkippedNullKeyRows,
       SUM(CASE WHEN b.SnapshotCount > 1 THEN 1 ELSE 0 END) AS MultiSnapshotDays
    FROM vendor.Gaslytics_Pipeline_Flows_BuildDay AS b
    GROUP BY b.Source
    ORDER BY b.Source;

SELECT e.EventName, e.EventAtUtc, e.Detail
    FROM vendor.Gaslytics_Pipeline_Flows_BuildEvent AS e
    ORDER BY e.EventAtUtc;

IF (APPLOCK_MODE(N'public', N'Mako.vendor.Gaslytics_Pipeline_Flows.Build', N'Session') <> N'NoLock')
    BEGIN
        EXEC sp_releaseapplock @Resource = N'Mako.vendor.Gaslytics_Pipeline_Flows.Build', @LockOwner = 'Session';
    END
GO

SET NOEXEC OFF;
GO
