USE [Mako];
GO

-- =====================================================================================
-- Eurostat H1 - Mako: code key, flags and DLP columns on the four in-place tables
-- (design §9.5 H1, P7, P8, E2, E4, E6; facts §13a)                              ⚠ DELETES
--
-- WHERE IT RUNS    ARMH-OPSDB01 / Mako (reads Eurostat.arm read-only). 🔒 PROD write: owner
--                  only. Outside 06:00-07:00 Central: the legacy API_Loader runs 06:05.
-- ORDER (§10)      Step 6, after the >= 7-day shadow and the owner's approval of the
--                  unresolved-label list (the list below). Then H2 (chdd), then H3, H4.
--                  The legacy loader keeps running: the patched procs write the new shape.
--
-- WHAT IT CHANGES  ESTAT.nrg_cb_gasm, nrg_ti_gasm, nrg_te_gasm, nrg_cb_pem, IN PLACE (Ids kept):
--   Part 0  Read-only pre-checks. Nothing changes unless ALL pass: objects and the §13a
--           column types; no partial earlier run; no legacy proc executing now; Eurostat's
--           arm.DimensionCode has every dataset and no label that maps to two codes within
--           one dimension; per table, every label that resolves to NO code is on the
--           owner-approved list, those rows are <= 5% of the table, and the resolved code key
--           is unique. Lists every unresolved label (approved or not) as a result set.
--   Part 1  Adds nullable columns (metadata-only; no WITH VALUES): the code columns
--           VARCHAR(20), ObsFlag VARCHAR(10), ConfStatus VARCHAR(4), dlp_last_update
--           DATETIME2(3) (§13a: so the merge compares exactly), update_timestamp DATETIME
--           DEFAULT GETDATE(), IsDLP BIT DEFAULT 0. Makes API_Log_Id nullable, and
--           nrg_cb_gasm.Value nullable (§13a: it is the only FLOAT NOT NULL; E2 needs NULL).
--           update_timestamp is NULLABLE here, unlike the house NOT NULL: adding NOT NULL to
--           a 2.6M-row table is not metadata-only on every edition. Existing rows keep NULL in
--           update_timestamp / IsDLP (= written before DLP).
--   Part 2  ESTAT.<table>_Removed: the table's columns + RemovedAtUtc, RemovedReason (E4).
--   Part 3  Per table (smallest first), each step re-checked so a re-run resumes:
--           3. codes resolved from labels through Eurostat.arm.DimensionCode, using every
--              label arm holds, current or not (PreviousLabelEn is not used), one TimeYear
--              per statement so the log stays bounded;
--           4. rows still unresolved: refuses unless every such label is on the approved
--              list and the rows are <= 5%; then archives them to _Removed ('StaleLabel') and
--              deletes them, one TimeYear per transaction;
--           5. refuses if (TimeYear, TimeMonth, codes) is not unique;
--           6. code columns NOT NULL (a validating scan) and UNIQUE NONCLUSTERED
--              UX_<table>_NaturalKey (TimeYear, TimeMonth, FreqCode, <codes in cube order>)
--              in one transaction; IX_<table>_dlp_last_update. The clustered PK
--              (TimeYear, TimeMonth, Id) is NOT changed (E6).
--   Part 4  Gate: the procs below are patched only when all four tables have their UX index.
--   Part 5  P8: staging.usp_API_Eurostat_<code>_Process (x4) now resolve the staged labels to
--           codes, MERGE ON (TimeYear, TimeMonth, codes), update Value and the labels when
--           changed (NULL-safe), insert with codes and IsDLP = 0, never touch
--           dlp_last_update, and fail the run loudly (51670) on a label they cannot
--           resolve. nrg_cb_gasm's cleans its OWN staging table (D2), bounded per run.
--   Part 6  sp_refreshview on the four views; a report.
-- If a part refuses, it raises an error and sets NOEXEC ON: later batches compile but do not
-- run (they may print "Invalid column name" while compiling; nothing executes).
--
-- The patched legacy procs read Eurostat.arm.DimensionCode under the legacy API_Loader's
--   own login. Verified 2026-12-16 (design §13a): that login is ARM\sqltask_svc, which
--   001 makes db_owner of Eurostat, so no extra grant is needed. Only if the legacy login
--   ever changes would every legacy run fail with 51670 / a permission error.
--
-- REVERT
--   Procs: 2026-12-16_MakoEurostatTables_Revert.sql restores the four verbatim from the
--   2026-12-16 capture - only after the schema is reverted by hand (its guard says how).
--   Schema: not reverted by design (P8 makes rollback a config switch, §9.7). By hand, if
--   ever needed: DROP INDEX UX_<table>_NaturalKey; ALTER the code columns back to NULL.
--   Deleted rows: re-insert from ESTAT.<table>_Removed (all columns but RemovedAtUtc /
--   RemovedReason; SET IDENTITY_INSERT ON to keep their Ids).
-- =====================================================================================

SET NOCOUNT ON;
GO

-- -------------------------------------------------------------------------------------
-- Session work tables (they live until the end of this script's session).
-- -------------------------------------------------------------------------------------
DROP TABLE IF EXISTS #EurostatH1Approved;
DROP TABLE IF EXISTS #EurostatH1Map;
DROP TABLE IF EXISTS #EurostatH1Unresolved;

CREATE TABLE #EurostatH1Approved
(
    TableName   NVARCHAR(128) COLLATE DATABASE_DEFAULT NOT NULL,
    LabelColumn NVARCHAR(128) COLLATE DATABASE_DEFAULT NOT NULL,
    Label       NVARCHAR(150) COLLATE DATABASE_DEFAULT NOT NULL,
    PRIMARY KEY (TableName, LabelColumn, Label)
);

CREATE TABLE #EurostatH1Map
(
    DatasetCode VARCHAR(20)   COLLATE DATABASE_DEFAULT NOT NULL,
    DimensionId VARCHAR(20)   COLLATE DATABASE_DEFAULT NOT NULL,
    LabelEn     NVARCHAR(150) COLLATE DATABASE_DEFAULT NOT NULL,
    Code        VARCHAR(20)   COLLATE DATABASE_DEFAULT NOT NULL,
    PRIMARY KEY (DatasetCode, DimensionId, LabelEn)
);

CREATE TABLE #EurostatH1Unresolved
(
    TableName   NVARCHAR(128) COLLATE DATABASE_DEFAULT NOT NULL,
    LabelColumn NVARCHAR(128) COLLATE DATABASE_DEFAULT NOT NULL,
    Label       NVARCHAR(150) COLLATE DATABASE_DEFAULT NULL,
    MakoRows    BIGINT        NOT NULL
);
GO

-- =====================================================================================
-- ⚠ THE OWNER-APPROVED LIST (§9.5 H1 step 4). Mako labels that resolve to NO code; their rows
-- are archived to ESTAT.<table>_Removed and then deleted. Pre-filled with the three the design
-- expects (API §8.4, §11.7). The owner confirms them against the shadow's UNRESOLVED_LABEL
-- output (EXEC Eurostat.arm.usp_CompareArmToMako, label mode, full window) and adds every
-- other approved entry here, one row each - e.g. nrg_te_gasm's 167th partner label (§13
-- item 10). Any unresolved label NOT listed stops the script before it changes anything.
-- =====================================================================================
INSERT INTO #EurostatH1Approved (TableName, LabelColumn, Label)
    VALUES (N'nrg_ti_gasm', N'Partner', N'South Korea'),                        -- KR, renamed 2026-11-17
           (N'nrg_te_gasm', N'Partner', N'South Korea'),                        -- KR, renamed 2026-11-17
           (N'nrg_cb_pem',  N'SIEC',    N'Combustible fuels - non-renewable');  -- CF_NR, gone since 2026-06-04
GO

-- -------------------------------------------------------------------------------------
-- Part 0. Pre-checks - READ-ONLY.
-- -------------------------------------------------------------------------------------
SET NOCOUNT ON;

DECLARE @Problems          NVARCHAR(4000) = N'',
        @Bad               NVARCHAR(MAX),
        @Rows              BIGINT,
        @Unres             BIGINT,
        @Pending           INT,
        @Loaded            INT,
        @MapLoaded         BIT            = 0,
        @MaxRemoveFraction DECIMAL(9,6)   = 0.05;

IF (OBJECT_ID(N'ESTAT.nrg_cb_gasm', N'U') IS NULL
    OR OBJECT_ID(N'ESTAT.nrg_ti_gasm', N'U') IS NULL
    OR OBJECT_ID(N'ESTAT.nrg_te_gasm', N'U') IS NULL
    OR OBJECT_ID(N'ESTAT.nrg_cb_pem', N'U') IS NULL
    OR OBJECT_ID(N'staging.API_Eurostat_nrg_cb_gasm', N'U') IS NULL
    OR OBJECT_ID(N'staging.API_Eurostat_nrg_ti_gasm', N'U') IS NULL
    OR OBJECT_ID(N'staging.API_Eurostat_nrg_te_gasm', N'U') IS NULL
    OR OBJECT_ID(N'staging.API_Eurostat_nrg_cb_pem', N'U') IS NULL
    OR OBJECT_ID(N'staging.usp_API_Eurostat_nrg_cb_gasm_Process', N'P') IS NULL
    OR OBJECT_ID(N'staging.usp_API_Eurostat_nrg_ti_gasm_Process', N'P') IS NULL
    OR OBJECT_ID(N'staging.usp_API_Eurostat_nrg_te_gasm_Process', N'P') IS NULL
    OR OBJECT_ID(N'staging.usp_API_Eurostat_nrg_cb_pem_Process', N'P') IS NULL
    OR OBJECT_ID(N'vendor.API_Info_Log', N'U') IS NULL)
    BEGIN
        SET @Problems += N' An ESTAT table, a staging table, a legacy proc or vendor.API_Info_Log is missing.';
    END

IF (ISNULL(COLUMNPROPERTY(OBJECT_ID(N'ESTAT.nrg_cb_gasm'), N'Id', 'IsIdentity'), 0) <> 1
    OR ISNULL(COLUMNPROPERTY(OBJECT_ID(N'ESTAT.nrg_ti_gasm'), N'Id', 'IsIdentity'), 0) <> 1
    OR ISNULL(COLUMNPROPERTY(OBJECT_ID(N'ESTAT.nrg_te_gasm'), N'Id', 'IsIdentity'), 0) <> 1
    OR ISNULL(COLUMNPROPERTY(OBJECT_ID(N'ESTAT.nrg_cb_pem'), N'Id', 'IsIdentity'), 0) <> 1)
    BEGIN
        SET @Problems += N' Id is not an IDENTITY on all four tables (verified 2026-12-16 that it is).';
    END

-- The legacy columns as read from the live catalog on 2026-12-16 (§13a): names and types.
DECLARE @Expect TABLE
(
    TableName  NVARCHAR(128) NOT NULL,
    ColumnName SYSNAME       NOT NULL,
    TypeName   SYSNAME       NOT NULL,
    MaxLength  SMALLINT      NOT NULL
);

INSERT INTO @Expect (TableName, ColumnName, TypeName, MaxLength)
    VALUES (N'ESTAT.nrg_cb_gasm', N'Id',                 N'int',      4),
           (N'ESTAT.nrg_cb_gasm', N'RecordDate',         N'datetime', 8),
           (N'ESTAT.nrg_cb_gasm', N'API_Log_Id',         N'int',      4),
           (N'ESTAT.nrg_cb_gasm', N'TimeFrequency',      N'nvarchar', 300),
           (N'ESTAT.nrg_cb_gasm', N'EnergyBalance',      N'nvarchar', 300),
           (N'ESTAT.nrg_cb_gasm', N'SIEC',               N'nvarchar', 300),
           (N'ESTAT.nrg_cb_gasm', N'UnitOfMeasure',      N'nvarchar', 300),
           (N'ESTAT.nrg_cb_gasm', N'GeopiliticalEntity', N'nvarchar', 300),
           (N'ESTAT.nrg_cb_gasm', N'TimeYear',           N'int',      4),
           (N'ESTAT.nrg_cb_gasm', N'TimeMonth',          N'int',      4),
           (N'ESTAT.nrg_cb_gasm', N'Value',              N'float',    8),
           (N'ESTAT.nrg_ti_gasm', N'Id',                 N'int',      4),
           (N'ESTAT.nrg_ti_gasm', N'RecordDate',         N'datetime', 8),
           (N'ESTAT.nrg_ti_gasm', N'API_Log_Id',         N'int',      4),
           (N'ESTAT.nrg_ti_gasm', N'TimeFrequency',      N'nvarchar', 300),
           (N'ESTAT.nrg_ti_gasm', N'SIEC',               N'nvarchar', 300),
           (N'ESTAT.nrg_ti_gasm', N'Partner',            N'nvarchar', 300),
           (N'ESTAT.nrg_ti_gasm', N'UnitOfMeasure',      N'nvarchar', 300),
           (N'ESTAT.nrg_ti_gasm', N'GeopiliticalEntity', N'nvarchar', 300),
           (N'ESTAT.nrg_ti_gasm', N'TimeYear',           N'int',      4),
           (N'ESTAT.nrg_ti_gasm', N'TimeMonth',          N'int',      4),
           (N'ESTAT.nrg_ti_gasm', N'Value',              N'float',    8),
           (N'ESTAT.nrg_te_gasm', N'Id',                 N'int',      4),
           (N'ESTAT.nrg_te_gasm', N'RecordDate',         N'datetime', 8),
           (N'ESTAT.nrg_te_gasm', N'API_Log_Id',         N'int',      4),
           (N'ESTAT.nrg_te_gasm', N'TimeFrequency',      N'nvarchar', 300),
           (N'ESTAT.nrg_te_gasm', N'SIEC',               N'nvarchar', 300),
           (N'ESTAT.nrg_te_gasm', N'Partner',            N'nvarchar', 300),
           (N'ESTAT.nrg_te_gasm', N'UnitOfMeasure',      N'nvarchar', 300),
           (N'ESTAT.nrg_te_gasm', N'GeopiliticalEntity', N'nvarchar', 300),
           (N'ESTAT.nrg_te_gasm', N'TimeYear',           N'int',      4),
           (N'ESTAT.nrg_te_gasm', N'TimeMonth',          N'int',      4),
           (N'ESTAT.nrg_te_gasm', N'Value',              N'float',    8),
           (N'ESTAT.nrg_cb_pem',  N'Id',                 N'int',      4),
           (N'ESTAT.nrg_cb_pem',  N'RecordDate',         N'datetime', 8),
           (N'ESTAT.nrg_cb_pem',  N'API_Log_Id',         N'int',      4),
           (N'ESTAT.nrg_cb_pem',  N'TimeFrequency',      N'nvarchar', 300),
           (N'ESTAT.nrg_cb_pem',  N'SIEC',               N'nvarchar', 300),
           (N'ESTAT.nrg_cb_pem',  N'UnitOfMeasure',      N'nvarchar', 300),
           (N'ESTAT.nrg_cb_pem',  N'GeopiliticalEntity', N'nvarchar', 300),
           (N'ESTAT.nrg_cb_pem',  N'TimeYear',           N'int',      4),
           (N'ESTAT.nrg_cb_pem',  N'TimeMonth',          N'int',      4),
           (N'ESTAT.nrg_cb_pem',  N'Value',              N'float',    8);

SELECT @Bad = STRING_AGG(CAST(CONCAT(e.TableName, N'.', e.ColumnName) AS NVARCHAR(MAX)), N', ')
    FROM @Expect AS e
        LEFT JOIN sys.columns AS c
            ON  c.object_id = OBJECT_ID(e.TableName)
            AND c.name = e.ColumnName
    WHERE c.column_id IS NULL
       OR TYPE_NAME(c.user_type_id) <> e.TypeName
       OR c.max_length <> e.MaxLength;

IF (@Bad IS NOT NULL)
    BEGIN
        SET @Problems += CONCAT(N' Columns differ from the 2026-12-16 catalog: ', LEFT(@Bad, 600), N'.');
    END

-- The columns Part 1 adds: all present (a re-run) or none (a first run), never some.
DECLARE @NewCols TABLE (TableName NVARCHAR(128) NOT NULL, ColumnName SYSNAME NOT NULL);

INSERT INTO @NewCols (TableName, ColumnName)
    SELECT t.TableName, n.ColumnName
        FROM (
            VALUES (N'ESTAT.nrg_cb_gasm'), (N'ESTAT.nrg_ti_gasm'), (N'ESTAT.nrg_te_gasm'), (N'ESTAT.nrg_cb_pem')
        ) AS t (TableName)
            CROSS JOIN (
                VALUES (N'FreqCode'), (N'SiecCode'), (N'UnitCode'), (N'GeoCode'), (N'ObsFlag'), (N'ConfStatus'),
                       (N'dlp_last_update'), (N'update_timestamp'), (N'IsDLP')
            ) AS n (ColumnName);

INSERT INTO @NewCols (TableName, ColumnName)
    VALUES (N'ESTAT.nrg_cb_gasm', N'NrgBalCode'),
           (N'ESTAT.nrg_ti_gasm', N'PartnerCode'),
           (N'ESTAT.nrg_te_gasm', N'PartnerCode');

SET @Bad = NULL;

SELECT @Bad = STRING_AGG(CAST(x.TableName AS NVARCHAR(MAX)), N', ')
    FROM (
        SELECT n.TableName
            FROM @NewCols AS n
                LEFT JOIN sys.columns AS c
                    ON  c.object_id = OBJECT_ID(n.TableName)
                    AND c.name = n.ColumnName
            GROUP BY n.TableName
            HAVING COUNT(c.column_id) NOT IN (0, COUNT(*))
    ) AS x;

IF (@Bad IS NOT NULL)
    BEGIN
        SET @Problems += CONCAT(N' Some but not all of the new columns exist on: ', @Bad, N' (a partial earlier change; inspect by hand).');
    END

IF (EXISTS (
        SELECT 1
            FROM sys.columns AS c
            WHERE c.object_id IN (OBJECT_ID(N'ESTAT.nrg_cb_gasm'), OBJECT_ID(N'ESTAT.nrg_ti_gasm'),
                                  OBJECT_ID(N'ESTAT.nrg_te_gasm'), OBJECT_ID(N'ESTAT.nrg_cb_pem'))
              AND c.name = N'dlp_last_update'
              AND (TYPE_NAME(c.user_type_id) <> N'datetime2' OR c.scale <> 3)
    ))
    BEGIN
        SET @Problems += N' An existing dlp_last_update is not DATETIME2(3).';
    END

IF (EXISTS (
        SELECT 1
            FROM sys.sql_expression_dependencies AS d
            WHERE d.is_schema_bound_reference = 1
              AND d.referenced_id IN (OBJECT_ID(N'ESTAT.nrg_cb_gasm'), OBJECT_ID(N'ESTAT.nrg_ti_gasm'),
                                      OBJECT_ID(N'ESTAT.nrg_te_gasm'), OBJECT_ID(N'ESTAT.nrg_cb_pem'))
    ))
    BEGIN
        SET @Problems += N' A schema-bound object references one of the tables; ALTER COLUMN would fail.';
    END

IF (EXISTS (
        SELECT 1
            FROM sys.dm_exec_requests AS r
                CROSS APPLY sys.dm_exec_sql_text(r.sql_handle) AS q
            WHERE r.session_id <> @@SPID
              AND q.dbid = DB_ID()
              AND q.objectid IN (OBJECT_ID(N'staging.usp_API_Eurostat_nrg_cb_gasm_Process'),
                                 OBJECT_ID(N'staging.usp_API_Eurostat_nrg_ti_gasm_Process'),
                                 OBJECT_ID(N'staging.usp_API_Eurostat_nrg_te_gasm_Process'),
                                 OBJECT_ID(N'staging.usp_API_Eurostat_nrg_cb_pem_Process'),
                                 OBJECT_ID(N'staging.usp_API_Eurostat_nrg_chdd_m_Process'))
    ))
    BEGIN
        SET @Problems += N' A legacy Eurostat process proc is executing right now; wait for the legacy run to finish.';
    END

-- Eurostat: the shadow has loaded every dataset; no label maps to two codes in one dimension.
IF (DB_ID(N'Eurostat') IS NULL
    OR OBJECT_ID(N'Eurostat.arm.DimensionCode', N'U') IS NULL
    OR OBJECT_ID(N'Eurostat.arm.Dataset', N'U') IS NULL)
    BEGIN
        SET @Problems += N' Database Eurostat or arm.DimensionCode / arm.Dataset is missing (deploy sql/Eurostat 001-004 and run the shadow first).';
    END
ELSE
    BEGIN
        EXEC sp_executesql
            N'SELECT @n = COUNT(DISTINCT d.DatasetCode)
                  FROM Eurostat.arm.Dataset AS d
                  WHERE d.DatasetCode IN (''nrg_cb_gasm'', ''nrg_ti_gasm'', ''nrg_te_gasm'', ''nrg_cb_pem'');',
            N'@n INT OUTPUT',
            @n = @Loaded OUTPUT;

        IF (ISNULL(@Loaded, 0) < 4)
            BEGIN
                SET @Problems += N' Eurostat.arm.Dataset does not hold all four datasets yet (the shadow has not loaded them).';
            END

        SET @Bad = NULL;

        EXEC sp_executesql
            N'SELECT @x = STRING_AGG(CAST(CONCAT(a.DatasetCode, N''.'', a.DimensionId, N'' "'', a.LabelEn, N''"'') AS NVARCHAR(MAX)), N''; '')
                  FROM (
                      SELECT d.DatasetCode, d.DimensionId, d.LabelEn
                          FROM Eurostat.arm.DimensionCode AS d
                          WHERE d.DatasetCode IN (''nrg_cb_gasm'', ''nrg_ti_gasm'', ''nrg_te_gasm'', ''nrg_cb_pem'')
                          GROUP BY d.DatasetCode, d.DimensionId, d.LabelEn
                          HAVING COUNT(*) > 1
                  ) AS a;',
            N'@x NVARCHAR(MAX) OUTPUT',
            @x = @Bad OUTPUT;

        IF (@Bad IS NOT NULL)
            BEGIN
                SET @Problems += CONCAT(N' A label maps to two codes within one dimension (§9.5 H1 step 3): ', LEFT(@Bad, 600), N'.');
            END
        ELSE
            BEGIN
                EXEC sp_executesql
                    N'INSERT INTO #EurostatH1Map (DatasetCode, DimensionId, LabelEn, Code)
                          SELECT d.DatasetCode, d.DimensionId, d.LabelEn, d.Code
                              FROM Eurostat.arm.DimensionCode AS d
                              WHERE d.DatasetCode IN (''nrg_cb_gasm'', ''nrg_ti_gasm'', ''nrg_te_gasm'', ''nrg_cb_pem'');';

                SET @MapLoaded = 1;
            END
    END

-- ---- per table, only while the table is not yet keyed on codes ----------------------
IF (@Problems = N''
    AND @MapLoaded = 1
    AND NOT EXISTS (
            SELECT 1
                FROM sys.indexes
                WHERE object_id = OBJECT_ID(N'ESTAT.nrg_cb_gasm')
                  AND name = N'UX_nrg_cb_gasm_NaturalKey'
        ))
    BEGIN
        INSERT INTO #EurostatH1Unresolved (TableName, LabelColumn, Label, MakoRows)
            SELECT N'nrg_cb_gasm', v.Col, v.Label, COUNT_BIG(*)
                FROM ESTAT.nrg_cb_gasm AS t
                    CROSS APPLY (
                        VALUES (N'TimeFrequency', 'freq', t.TimeFrequency),
                               (N'EnergyBalance', 'nrg_bal', t.EnergyBalance),
                               (N'SIEC', 'siec', t.SIEC),
                               (N'UnitOfMeasure', 'unit', t.UnitOfMeasure),
                               (N'GeopiliticalEntity', 'geo', t.GeopiliticalEntity)
                    ) AS v (Col, DimId, Label)
                WHERE NOT EXISTS (
                        SELECT 1
                            FROM #EurostatH1Map AS m
                            WHERE m.DatasetCode = 'nrg_cb_gasm'
                              AND m.DimensionId = v.DimId
                              AND m.LabelEn = v.Label
                      )
                GROUP BY v.Col, v.Label;

        SELECT @Rows = COUNT_BIG(*),
               @Unres = ISNULL(SUM(CASE WHEN m1.Code IS NULL OR m2.Code IS NULL OR m3.Code IS NULL OR m4.Code IS NULL OR m5.Code IS NULL THEN 1 ELSE 0 END), 0)
            FROM ESTAT.nrg_cb_gasm AS t
                LEFT JOIN #EurostatH1Map AS m1
                    ON  m1.DatasetCode = 'nrg_cb_gasm'
                    AND m1.DimensionId = 'freq'
                    AND m1.LabelEn = t.TimeFrequency
                LEFT JOIN #EurostatH1Map AS m2
                    ON  m2.DatasetCode = 'nrg_cb_gasm'
                    AND m2.DimensionId = 'nrg_bal'
                    AND m2.LabelEn = t.EnergyBalance
                LEFT JOIN #EurostatH1Map AS m3
                    ON  m3.DatasetCode = 'nrg_cb_gasm'
                    AND m3.DimensionId = 'siec'
                    AND m3.LabelEn = t.SIEC
                LEFT JOIN #EurostatH1Map AS m4
                    ON  m4.DatasetCode = 'nrg_cb_gasm'
                    AND m4.DimensionId = 'unit'
                    AND m4.LabelEn = t.UnitOfMeasure
                LEFT JOIN #EurostatH1Map AS m5
                    ON  m5.DatasetCode = 'nrg_cb_gasm'
                    AND m5.DimensionId = 'geo'
                    AND m5.LabelEn = t.GeopiliticalEntity;

        IF (CAST(@Unres AS DECIMAL(19,2)) > @MaxRemoveFraction * @Rows)
            BEGIN
                SET @Problems += CONCAT(N' nrg_cb_gasm: ', @Unres, N' of ', @Rows, N' rows have an unresolved label (more than 5%).');
            END

        SET @Bad = NULL;

        SELECT @Bad = STRING_AGG(CAST(CONCAT(x.TimeYear, N'-', x.TimeMonth, N' ', x.C1, N'.', x.C2, N'.', x.C3, N'.', x.C4, N'.', x.C5, N' x', x.N) AS NVARCHAR(MAX)), N'; ')
            FROM (
                SELECT TOP (5) t.TimeYear, t.TimeMonth, m1.Code AS C1, m2.Code AS C2, m3.Code AS C3, m4.Code AS C4, m5.Code AS C5, COUNT_BIG(*) AS N
                    FROM ESTAT.nrg_cb_gasm AS t
                        JOIN #EurostatH1Map AS m1
                            ON  m1.DatasetCode = 'nrg_cb_gasm'
                            AND m1.DimensionId = 'freq'
                            AND m1.LabelEn = t.TimeFrequency
                        JOIN #EurostatH1Map AS m2
                            ON  m2.DatasetCode = 'nrg_cb_gasm'
                            AND m2.DimensionId = 'nrg_bal'
                            AND m2.LabelEn = t.EnergyBalance
                        JOIN #EurostatH1Map AS m3
                            ON  m3.DatasetCode = 'nrg_cb_gasm'
                            AND m3.DimensionId = 'siec'
                            AND m3.LabelEn = t.SIEC
                        JOIN #EurostatH1Map AS m4
                            ON  m4.DatasetCode = 'nrg_cb_gasm'
                            AND m4.DimensionId = 'unit'
                            AND m4.LabelEn = t.UnitOfMeasure
                        JOIN #EurostatH1Map AS m5
                            ON  m5.DatasetCode = 'nrg_cb_gasm'
                            AND m5.DimensionId = 'geo'
                            AND m5.LabelEn = t.GeopiliticalEntity
                    GROUP BY t.TimeYear, t.TimeMonth, m1.Code, m2.Code, m3.Code, m4.Code, m5.Code
                    HAVING COUNT_BIG(*) > 1
                    ORDER BY t.TimeYear, t.TimeMonth
            ) AS x;

        IF (@Bad IS NOT NULL)
            BEGIN
                SET @Problems += CONCAT(N' nrg_cb_gasm: the resolved code key is not unique: ', LEFT(@Bad, 400), N'.');
            END
    END

IF (@Problems = N''
    AND @MapLoaded = 1
    AND NOT EXISTS (
            SELECT 1
                FROM sys.indexes
                WHERE object_id = OBJECT_ID(N'ESTAT.nrg_cb_pem')
                  AND name = N'UX_nrg_cb_pem_NaturalKey'
        ))
    BEGIN
        INSERT INTO #EurostatH1Unresolved (TableName, LabelColumn, Label, MakoRows)
            SELECT N'nrg_cb_pem', v.Col, v.Label, COUNT_BIG(*)
                FROM ESTAT.nrg_cb_pem AS t
                    CROSS APPLY (
                        VALUES (N'TimeFrequency', 'freq', t.TimeFrequency),
                               (N'SIEC', 'siec', t.SIEC),
                               (N'UnitOfMeasure', 'unit', t.UnitOfMeasure),
                               (N'GeopiliticalEntity', 'geo', t.GeopiliticalEntity)
                    ) AS v (Col, DimId, Label)
                WHERE NOT EXISTS (
                        SELECT 1
                            FROM #EurostatH1Map AS m
                            WHERE m.DatasetCode = 'nrg_cb_pem'
                              AND m.DimensionId = v.DimId
                              AND m.LabelEn = v.Label
                      )
                GROUP BY v.Col, v.Label;

        SELECT @Rows = COUNT_BIG(*),
               @Unres = ISNULL(SUM(CASE WHEN m1.Code IS NULL OR m2.Code IS NULL OR m3.Code IS NULL OR m4.Code IS NULL THEN 1 ELSE 0 END), 0)
            FROM ESTAT.nrg_cb_pem AS t
                LEFT JOIN #EurostatH1Map AS m1
                    ON  m1.DatasetCode = 'nrg_cb_pem'
                    AND m1.DimensionId = 'freq'
                    AND m1.LabelEn = t.TimeFrequency
                LEFT JOIN #EurostatH1Map AS m2
                    ON  m2.DatasetCode = 'nrg_cb_pem'
                    AND m2.DimensionId = 'siec'
                    AND m2.LabelEn = t.SIEC
                LEFT JOIN #EurostatH1Map AS m3
                    ON  m3.DatasetCode = 'nrg_cb_pem'
                    AND m3.DimensionId = 'unit'
                    AND m3.LabelEn = t.UnitOfMeasure
                LEFT JOIN #EurostatH1Map AS m4
                    ON  m4.DatasetCode = 'nrg_cb_pem'
                    AND m4.DimensionId = 'geo'
                    AND m4.LabelEn = t.GeopiliticalEntity;

        IF (CAST(@Unres AS DECIMAL(19,2)) > @MaxRemoveFraction * @Rows)
            BEGIN
                SET @Problems += CONCAT(N' nrg_cb_pem: ', @Unres, N' of ', @Rows, N' rows have an unresolved label (more than 5%).');
            END

        SET @Bad = NULL;

        SELECT @Bad = STRING_AGG(CAST(CONCAT(x.TimeYear, N'-', x.TimeMonth, N' ', x.C1, N'.', x.C2, N'.', x.C3, N'.', x.C4, N' x', x.N) AS NVARCHAR(MAX)), N'; ')
            FROM (
                SELECT TOP (5) t.TimeYear, t.TimeMonth, m1.Code AS C1, m2.Code AS C2, m3.Code AS C3, m4.Code AS C4, COUNT_BIG(*) AS N
                    FROM ESTAT.nrg_cb_pem AS t
                        JOIN #EurostatH1Map AS m1
                            ON  m1.DatasetCode = 'nrg_cb_pem'
                            AND m1.DimensionId = 'freq'
                            AND m1.LabelEn = t.TimeFrequency
                        JOIN #EurostatH1Map AS m2
                            ON  m2.DatasetCode = 'nrg_cb_pem'
                            AND m2.DimensionId = 'siec'
                            AND m2.LabelEn = t.SIEC
                        JOIN #EurostatH1Map AS m3
                            ON  m3.DatasetCode = 'nrg_cb_pem'
                            AND m3.DimensionId = 'unit'
                            AND m3.LabelEn = t.UnitOfMeasure
                        JOIN #EurostatH1Map AS m4
                            ON  m4.DatasetCode = 'nrg_cb_pem'
                            AND m4.DimensionId = 'geo'
                            AND m4.LabelEn = t.GeopiliticalEntity
                    GROUP BY t.TimeYear, t.TimeMonth, m1.Code, m2.Code, m3.Code, m4.Code
                    HAVING COUNT_BIG(*) > 1
                    ORDER BY t.TimeYear, t.TimeMonth
            ) AS x;

        IF (@Bad IS NOT NULL)
            BEGIN
                SET @Problems += CONCAT(N' nrg_cb_pem: the resolved code key is not unique: ', LEFT(@Bad, 400), N'.');
            END
    END

IF (@Problems = N''
    AND @MapLoaded = 1
    AND NOT EXISTS (
            SELECT 1
                FROM sys.indexes
                WHERE object_id = OBJECT_ID(N'ESTAT.nrg_ti_gasm')
                  AND name = N'UX_nrg_ti_gasm_NaturalKey'
        ))
    BEGIN
        INSERT INTO #EurostatH1Unresolved (TableName, LabelColumn, Label, MakoRows)
            SELECT N'nrg_ti_gasm', v.Col, v.Label, COUNT_BIG(*)
                FROM ESTAT.nrg_ti_gasm AS t
                    CROSS APPLY (
                        VALUES (N'TimeFrequency', 'freq', t.TimeFrequency),
                               (N'SIEC', 'siec', t.SIEC),
                               (N'Partner', 'partner', t.Partner),
                               (N'UnitOfMeasure', 'unit', t.UnitOfMeasure),
                               (N'GeopiliticalEntity', 'geo', t.GeopiliticalEntity)
                    ) AS v (Col, DimId, Label)
                WHERE NOT EXISTS (
                        SELECT 1
                            FROM #EurostatH1Map AS m
                            WHERE m.DatasetCode = 'nrg_ti_gasm'
                              AND m.DimensionId = v.DimId
                              AND m.LabelEn = v.Label
                      )
                GROUP BY v.Col, v.Label;

        SELECT @Rows = COUNT_BIG(*),
               @Unres = ISNULL(SUM(CASE WHEN m1.Code IS NULL OR m2.Code IS NULL OR m3.Code IS NULL OR m4.Code IS NULL OR m5.Code IS NULL THEN 1 ELSE 0 END), 0)
            FROM ESTAT.nrg_ti_gasm AS t
                LEFT JOIN #EurostatH1Map AS m1
                    ON  m1.DatasetCode = 'nrg_ti_gasm'
                    AND m1.DimensionId = 'freq'
                    AND m1.LabelEn = t.TimeFrequency
                LEFT JOIN #EurostatH1Map AS m2
                    ON  m2.DatasetCode = 'nrg_ti_gasm'
                    AND m2.DimensionId = 'siec'
                    AND m2.LabelEn = t.SIEC
                LEFT JOIN #EurostatH1Map AS m3
                    ON  m3.DatasetCode = 'nrg_ti_gasm'
                    AND m3.DimensionId = 'partner'
                    AND m3.LabelEn = t.Partner
                LEFT JOIN #EurostatH1Map AS m4
                    ON  m4.DatasetCode = 'nrg_ti_gasm'
                    AND m4.DimensionId = 'unit'
                    AND m4.LabelEn = t.UnitOfMeasure
                LEFT JOIN #EurostatH1Map AS m5
                    ON  m5.DatasetCode = 'nrg_ti_gasm'
                    AND m5.DimensionId = 'geo'
                    AND m5.LabelEn = t.GeopiliticalEntity;

        IF (CAST(@Unres AS DECIMAL(19,2)) > @MaxRemoveFraction * @Rows)
            BEGIN
                SET @Problems += CONCAT(N' nrg_ti_gasm: ', @Unres, N' of ', @Rows, N' rows have an unresolved label (more than 5%).');
            END

        SET @Bad = NULL;

        SELECT @Bad = STRING_AGG(CAST(CONCAT(x.TimeYear, N'-', x.TimeMonth, N' ', x.C1, N'.', x.C2, N'.', x.C3, N'.', x.C4, N'.', x.C5, N' x', x.N) AS NVARCHAR(MAX)), N'; ')
            FROM (
                SELECT TOP (5) t.TimeYear, t.TimeMonth, m1.Code AS C1, m2.Code AS C2, m3.Code AS C3, m4.Code AS C4, m5.Code AS C5, COUNT_BIG(*) AS N
                    FROM ESTAT.nrg_ti_gasm AS t
                        JOIN #EurostatH1Map AS m1
                            ON  m1.DatasetCode = 'nrg_ti_gasm'
                            AND m1.DimensionId = 'freq'
                            AND m1.LabelEn = t.TimeFrequency
                        JOIN #EurostatH1Map AS m2
                            ON  m2.DatasetCode = 'nrg_ti_gasm'
                            AND m2.DimensionId = 'siec'
                            AND m2.LabelEn = t.SIEC
                        JOIN #EurostatH1Map AS m3
                            ON  m3.DatasetCode = 'nrg_ti_gasm'
                            AND m3.DimensionId = 'partner'
                            AND m3.LabelEn = t.Partner
                        JOIN #EurostatH1Map AS m4
                            ON  m4.DatasetCode = 'nrg_ti_gasm'
                            AND m4.DimensionId = 'unit'
                            AND m4.LabelEn = t.UnitOfMeasure
                        JOIN #EurostatH1Map AS m5
                            ON  m5.DatasetCode = 'nrg_ti_gasm'
                            AND m5.DimensionId = 'geo'
                            AND m5.LabelEn = t.GeopiliticalEntity
                    GROUP BY t.TimeYear, t.TimeMonth, m1.Code, m2.Code, m3.Code, m4.Code, m5.Code
                    HAVING COUNT_BIG(*) > 1
                    ORDER BY t.TimeYear, t.TimeMonth
            ) AS x;

        IF (@Bad IS NOT NULL)
            BEGIN
                SET @Problems += CONCAT(N' nrg_ti_gasm: the resolved code key is not unique: ', LEFT(@Bad, 400), N'.');
            END
    END

IF (@Problems = N''
    AND @MapLoaded = 1
    AND NOT EXISTS (
            SELECT 1
                FROM sys.indexes
                WHERE object_id = OBJECT_ID(N'ESTAT.nrg_te_gasm')
                  AND name = N'UX_nrg_te_gasm_NaturalKey'
        ))
    BEGIN
        INSERT INTO #EurostatH1Unresolved (TableName, LabelColumn, Label, MakoRows)
            SELECT N'nrg_te_gasm', v.Col, v.Label, COUNT_BIG(*)
                FROM ESTAT.nrg_te_gasm AS t
                    CROSS APPLY (
                        VALUES (N'TimeFrequency', 'freq', t.TimeFrequency),
                               (N'SIEC', 'siec', t.SIEC),
                               (N'Partner', 'partner', t.Partner),
                               (N'UnitOfMeasure', 'unit', t.UnitOfMeasure),
                               (N'GeopiliticalEntity', 'geo', t.GeopiliticalEntity)
                    ) AS v (Col, DimId, Label)
                WHERE NOT EXISTS (
                        SELECT 1
                            FROM #EurostatH1Map AS m
                            WHERE m.DatasetCode = 'nrg_te_gasm'
                              AND m.DimensionId = v.DimId
                              AND m.LabelEn = v.Label
                      )
                GROUP BY v.Col, v.Label;

        SELECT @Rows = COUNT_BIG(*),
               @Unres = ISNULL(SUM(CASE WHEN m1.Code IS NULL OR m2.Code IS NULL OR m3.Code IS NULL OR m4.Code IS NULL OR m5.Code IS NULL THEN 1 ELSE 0 END), 0)
            FROM ESTAT.nrg_te_gasm AS t
                LEFT JOIN #EurostatH1Map AS m1
                    ON  m1.DatasetCode = 'nrg_te_gasm'
                    AND m1.DimensionId = 'freq'
                    AND m1.LabelEn = t.TimeFrequency
                LEFT JOIN #EurostatH1Map AS m2
                    ON  m2.DatasetCode = 'nrg_te_gasm'
                    AND m2.DimensionId = 'siec'
                    AND m2.LabelEn = t.SIEC
                LEFT JOIN #EurostatH1Map AS m3
                    ON  m3.DatasetCode = 'nrg_te_gasm'
                    AND m3.DimensionId = 'partner'
                    AND m3.LabelEn = t.Partner
                LEFT JOIN #EurostatH1Map AS m4
                    ON  m4.DatasetCode = 'nrg_te_gasm'
                    AND m4.DimensionId = 'unit'
                    AND m4.LabelEn = t.UnitOfMeasure
                LEFT JOIN #EurostatH1Map AS m5
                    ON  m5.DatasetCode = 'nrg_te_gasm'
                    AND m5.DimensionId = 'geo'
                    AND m5.LabelEn = t.GeopiliticalEntity;

        IF (CAST(@Unres AS DECIMAL(19,2)) > @MaxRemoveFraction * @Rows)
            BEGIN
                SET @Problems += CONCAT(N' nrg_te_gasm: ', @Unres, N' of ', @Rows, N' rows have an unresolved label (more than 5%).');
            END

        SET @Bad = NULL;

        SELECT @Bad = STRING_AGG(CAST(CONCAT(x.TimeYear, N'-', x.TimeMonth, N' ', x.C1, N'.', x.C2, N'.', x.C3, N'.', x.C4, N'.', x.C5, N' x', x.N) AS NVARCHAR(MAX)), N'; ')
            FROM (
                SELECT TOP (5) t.TimeYear, t.TimeMonth, m1.Code AS C1, m2.Code AS C2, m3.Code AS C3, m4.Code AS C4, m5.Code AS C5, COUNT_BIG(*) AS N
                    FROM ESTAT.nrg_te_gasm AS t
                        JOIN #EurostatH1Map AS m1
                            ON  m1.DatasetCode = 'nrg_te_gasm'
                            AND m1.DimensionId = 'freq'
                            AND m1.LabelEn = t.TimeFrequency
                        JOIN #EurostatH1Map AS m2
                            ON  m2.DatasetCode = 'nrg_te_gasm'
                            AND m2.DimensionId = 'siec'
                            AND m2.LabelEn = t.SIEC
                        JOIN #EurostatH1Map AS m3
                            ON  m3.DatasetCode = 'nrg_te_gasm'
                            AND m3.DimensionId = 'partner'
                            AND m3.LabelEn = t.Partner
                        JOIN #EurostatH1Map AS m4
                            ON  m4.DatasetCode = 'nrg_te_gasm'
                            AND m4.DimensionId = 'unit'
                            AND m4.LabelEn = t.UnitOfMeasure
                        JOIN #EurostatH1Map AS m5
                            ON  m5.DatasetCode = 'nrg_te_gasm'
                            AND m5.DimensionId = 'geo'
                            AND m5.LabelEn = t.GeopiliticalEntity
                    GROUP BY t.TimeYear, t.TimeMonth, m1.Code, m2.Code, m3.Code, m4.Code, m5.Code
                    HAVING COUNT_BIG(*) > 1
                    ORDER BY t.TimeYear, t.TimeMonth
            ) AS x;

        IF (@Bad IS NOT NULL)
            BEGIN
                SET @Problems += CONCAT(N' nrg_te_gasm: the resolved code key is not unique: ', LEFT(@Bad, 400), N'.');
            END
    END

-- Every label that would be archived and deleted, approved or not (for the record).
SELECT u.TableName, u.LabelColumn, ISNULL(u.Label, N'(NULL)') AS Label, u.MakoRows,
       CASE
           WHEN a.Label IS NOT NULL THEN 'APPROVED'
           ELSE 'NOT APPROVED'
       END AS Approval
    FROM #EurostatH1Unresolved AS u
        LEFT JOIN #EurostatH1Approved AS a
            ON  a.TableName = u.TableName
            AND a.LabelColumn = u.LabelColumn
            AND a.Label = u.Label
    ORDER BY u.TableName, u.LabelColumn, u.MakoRows DESC;

SET @Bad = NULL;

SELECT @Bad = STRING_AGG(CAST(CONCAT(u.TableName, N'.', u.LabelColumn, N' = "', ISNULL(u.Label, N'(NULL)'), N'" (', u.MakoRows, N' row(s))') AS NVARCHAR(MAX)), N'; ')
    FROM #EurostatH1Unresolved AS u
    WHERE NOT EXISTS (
            SELECT 1
                FROM #EurostatH1Approved AS a
                WHERE a.TableName = u.TableName
                  AND a.LabelColumn = u.LabelColumn
                  AND a.Label = u.Label
          );

IF (@Bad IS NOT NULL)
    BEGIN
        SET @Problems += CONCAT(N' Unresolved label(s) NOT on the approved list: ', LEFT(@Bad, 1200), N'. Review them and add the approved ones to #EurostatH1Approved.');
    END

SELECT @Pending = COUNT(*)
    FROM vendor.API_Info_Log
    WHERE API_Id IN (37, 38, 40, 41)
      AND IsComplete = 1
      AND IsProcessed = 0;

IF (@Pending > 0)
    BEGIN
        PRINT CONCAT(N'H1 warning: ', @Pending, N' legacy API_Info_Log row(s) for ids 37/38/40/41 are complete but not yet processed; the patched procs process them after this script.');
    END

IF (@Problems <> N'')
    BEGIN
        RAISERROR(N'H1 refused, nothing changed:%s', 16, 1, @Problems);
        SET NOEXEC ON;
    END
ELSE
    BEGIN
        PRINT N'H1: pre-checks passed.';
    END
GO

-- -------------------------------------------------------------------------------------
-- Part 1. New columns (metadata-only) and nullability. One ALTER per table, so the columns
-- arrive together (Part 0 refuses a partial set).
-- -------------------------------------------------------------------------------------
IF (COL_LENGTH(N'ESTAT.nrg_cb_gasm', N'FreqCode') IS NULL)
    BEGIN
        ALTER TABLE ESTAT.nrg_cb_gasm
            ADD FreqCode            VARCHAR(20)  NULL,
                NrgBalCode          VARCHAR(20)  NULL,
                SiecCode            VARCHAR(20)  NULL,
                UnitCode            VARCHAR(20)  NULL,
                GeoCode             VARCHAR(20)  NULL,
                ObsFlag             VARCHAR(10)  NULL,
                ConfStatus          VARCHAR(4)   NULL,
                dlp_last_update DATETIME2(3) NULL,
                update_timestamp    DATETIME     NULL CONSTRAINT DF_ESTAT_nrg_cb_gasm_update_timestamp DEFAULT (GETDATE()),
                IsDLP               BIT          NULL CONSTRAINT DF_ESTAT_nrg_cb_gasm_IsDLP DEFAULT (0);
    END

IF (COL_LENGTH(N'ESTAT.nrg_ti_gasm', N'FreqCode') IS NULL)
    BEGIN
        ALTER TABLE ESTAT.nrg_ti_gasm
            ADD FreqCode            VARCHAR(20)  NULL,
                SiecCode            VARCHAR(20)  NULL,
                PartnerCode         VARCHAR(20)  NULL,
                UnitCode            VARCHAR(20)  NULL,
                GeoCode             VARCHAR(20)  NULL,
                ObsFlag             VARCHAR(10)  NULL,
                ConfStatus          VARCHAR(4)   NULL,
                dlp_last_update DATETIME2(3) NULL,
                update_timestamp    DATETIME     NULL CONSTRAINT DF_ESTAT_nrg_ti_gasm_update_timestamp DEFAULT (GETDATE()),
                IsDLP               BIT          NULL CONSTRAINT DF_ESTAT_nrg_ti_gasm_IsDLP DEFAULT (0);
    END

IF (COL_LENGTH(N'ESTAT.nrg_te_gasm', N'FreqCode') IS NULL)
    BEGIN
        ALTER TABLE ESTAT.nrg_te_gasm
            ADD FreqCode            VARCHAR(20)  NULL,
                SiecCode            VARCHAR(20)  NULL,
                PartnerCode         VARCHAR(20)  NULL,
                UnitCode            VARCHAR(20)  NULL,
                GeoCode             VARCHAR(20)  NULL,
                ObsFlag             VARCHAR(10)  NULL,
                ConfStatus          VARCHAR(4)   NULL,
                dlp_last_update DATETIME2(3) NULL,
                update_timestamp    DATETIME     NULL CONSTRAINT DF_ESTAT_nrg_te_gasm_update_timestamp DEFAULT (GETDATE()),
                IsDLP               BIT          NULL CONSTRAINT DF_ESTAT_nrg_te_gasm_IsDLP DEFAULT (0);
    END

IF (COL_LENGTH(N'ESTAT.nrg_cb_pem', N'FreqCode') IS NULL)
    BEGIN
        ALTER TABLE ESTAT.nrg_cb_pem
            ADD FreqCode            VARCHAR(20)  NULL,
                SiecCode            VARCHAR(20)  NULL,
                UnitCode            VARCHAR(20)  NULL,
                GeoCode             VARCHAR(20)  NULL,
                ObsFlag             VARCHAR(10)  NULL,
                ConfStatus          VARCHAR(4)   NULL,
                dlp_last_update DATETIME2(3) NULL,
                update_timestamp    DATETIME     NULL CONSTRAINT DF_ESTAT_nrg_cb_pem_update_timestamp DEFAULT (GETDATE()),
                IsDLP               BIT          NULL CONSTRAINT DF_ESTAT_nrg_cb_pem_IsDLP DEFAULT (0);
    END

IF (COLUMNPROPERTY(OBJECT_ID(N'ESTAT.nrg_cb_gasm'), N'API_Log_Id', 'AllowsNull') = 0)
    BEGIN
        ALTER TABLE ESTAT.nrg_cb_gasm ALTER COLUMN API_Log_Id INT NULL;
    END

IF (COLUMNPROPERTY(OBJECT_ID(N'ESTAT.nrg_ti_gasm'), N'API_Log_Id', 'AllowsNull') = 0)
    BEGIN
        ALTER TABLE ESTAT.nrg_ti_gasm ALTER COLUMN API_Log_Id INT NULL;
    END

IF (COLUMNPROPERTY(OBJECT_ID(N'ESTAT.nrg_te_gasm'), N'API_Log_Id', 'AllowsNull') = 0)
    BEGIN
        ALTER TABLE ESTAT.nrg_te_gasm ALTER COLUMN API_Log_Id INT NULL;
    END

IF (COLUMNPROPERTY(OBJECT_ID(N'ESTAT.nrg_cb_pem'), N'API_Log_Id', 'AllowsNull') = 0)
    BEGIN
        ALTER TABLE ESTAT.nrg_cb_pem ALTER COLUMN API_Log_Id INT NULL;
    END

-- §13a: nrg_cb_gasm.Value is FLOAT NOT NULL; E2 stores status-only cells with Value NULL.
IF (COLUMNPROPERTY(OBJECT_ID(N'ESTAT.nrg_cb_gasm'), N'Value', 'AllowsNull') = 0)
    BEGIN
        ALTER TABLE ESTAT.nrg_cb_gasm ALTER COLUMN Value FLOAT NULL;
    END

PRINT N'H1 part 1: columns in place; API_Log_Id (and nrg_cb_gasm.Value) nullable.';
GO

-- -------------------------------------------------------------------------------------
-- Part 2. Archive tables ESTAT.<table>_Removed: the table's columns in its order (after
-- Part 1), + RemovedAtUtc, RemovedReason. The UNION ALL is deliberate: SELECT ... INTO from a
-- UNION does not inherit the IDENTITY on Id, so DELETE ... OUTPUT deleted.* can store the
-- original Ids (a CROSS JOIN to a FROM-less derived table DOES inherit it). H5 reuses these
-- tables (RemovedReason 'Ghost').
-- -------------------------------------------------------------------------------------
-- An archive created by this script before 2026-12-21 (the CROSS JOIN form) carries the IDENTITY,
-- and Part 3's DELETE ... OUTPUT deleted.* INTO it then fails to compile (Msg 8101): the first run
-- on 2026-12-21 stopped there, its four archives created and still empty. Such an archive is
-- dropped here ONLY while it holds no row, and re-created below; a non-empty one is refused below.
IF (COLUMNPROPERTY(OBJECT_ID(N'ESTAT.nrg_cb_gasm_Removed', N'U'), N'Id', 'IsIdentity') = 1
    AND NOT EXISTS (
            SELECT 1
                FROM sys.partitions AS p
                WHERE p.object_id = OBJECT_ID(N'ESTAT.nrg_cb_gasm_Removed', N'U')
                  AND p.index_id IN (0, 1)
                  AND p.rows > 0
        ))
    BEGIN
        DROP TABLE ESTAT.nrg_cb_gasm_Removed;
        PRINT N'H1 part 2: dropped the empty ESTAT.nrg_cb_gasm_Removed (it carried the IDENTITY on Id); re-created below.';
    END

IF (COLUMNPROPERTY(OBJECT_ID(N'ESTAT.nrg_ti_gasm_Removed', N'U'), N'Id', 'IsIdentity') = 1
    AND NOT EXISTS (
            SELECT 1
                FROM sys.partitions AS p
                WHERE p.object_id = OBJECT_ID(N'ESTAT.nrg_ti_gasm_Removed', N'U')
                  AND p.index_id IN (0, 1)
                  AND p.rows > 0
        ))
    BEGIN
        DROP TABLE ESTAT.nrg_ti_gasm_Removed;
        PRINT N'H1 part 2: dropped the empty ESTAT.nrg_ti_gasm_Removed (it carried the IDENTITY on Id); re-created below.';
    END

IF (COLUMNPROPERTY(OBJECT_ID(N'ESTAT.nrg_te_gasm_Removed', N'U'), N'Id', 'IsIdentity') = 1
    AND NOT EXISTS (
            SELECT 1
                FROM sys.partitions AS p
                WHERE p.object_id = OBJECT_ID(N'ESTAT.nrg_te_gasm_Removed', N'U')
                  AND p.index_id IN (0, 1)
                  AND p.rows > 0
        ))
    BEGIN
        DROP TABLE ESTAT.nrg_te_gasm_Removed;
        PRINT N'H1 part 2: dropped the empty ESTAT.nrg_te_gasm_Removed (it carried the IDENTITY on Id); re-created below.';
    END

IF (COLUMNPROPERTY(OBJECT_ID(N'ESTAT.nrg_cb_pem_Removed', N'U'), N'Id', 'IsIdentity') = 1
    AND NOT EXISTS (
            SELECT 1
                FROM sys.partitions AS p
                WHERE p.object_id = OBJECT_ID(N'ESTAT.nrg_cb_pem_Removed', N'U')
                  AND p.index_id IN (0, 1)
                  AND p.rows > 0
        ))
    BEGIN
        DROP TABLE ESTAT.nrg_cb_pem_Removed;
        PRINT N'H1 part 2: dropped the empty ESTAT.nrg_cb_pem_Removed (it carried the IDENTITY on Id); re-created below.';
    END

IF (OBJECT_ID(N'ESTAT.nrg_cb_gasm_Removed', N'U') IS NULL)
    BEGIN
        SELECT t.*, CAST(NULL AS DATETIME2(3)) AS RemovedAtUtc, CAST(NULL AS VARCHAR(20)) AS RemovedReason
            INTO ESTAT.nrg_cb_gasm_Removed
            FROM ESTAT.nrg_cb_gasm AS t
            WHERE 1 = 0
        UNION ALL
        SELECT t.*, CAST(NULL AS DATETIME2(3)) AS RemovedAtUtc, CAST(NULL AS VARCHAR(20)) AS RemovedReason
            FROM ESTAT.nrg_cb_gasm AS t
            WHERE 1 = 0;
    END

IF (OBJECT_ID(N'ESTAT.nrg_ti_gasm_Removed', N'U') IS NULL)
    BEGIN
        SELECT t.*, CAST(NULL AS DATETIME2(3)) AS RemovedAtUtc, CAST(NULL AS VARCHAR(20)) AS RemovedReason
            INTO ESTAT.nrg_ti_gasm_Removed
            FROM ESTAT.nrg_ti_gasm AS t
            WHERE 1 = 0
        UNION ALL
        SELECT t.*, CAST(NULL AS DATETIME2(3)) AS RemovedAtUtc, CAST(NULL AS VARCHAR(20)) AS RemovedReason
            FROM ESTAT.nrg_ti_gasm AS t
            WHERE 1 = 0;
    END

IF (OBJECT_ID(N'ESTAT.nrg_te_gasm_Removed', N'U') IS NULL)
    BEGIN
        SELECT t.*, CAST(NULL AS DATETIME2(3)) AS RemovedAtUtc, CAST(NULL AS VARCHAR(20)) AS RemovedReason
            INTO ESTAT.nrg_te_gasm_Removed
            FROM ESTAT.nrg_te_gasm AS t
            WHERE 1 = 0
        UNION ALL
        SELECT t.*, CAST(NULL AS DATETIME2(3)) AS RemovedAtUtc, CAST(NULL AS VARCHAR(20)) AS RemovedReason
            FROM ESTAT.nrg_te_gasm AS t
            WHERE 1 = 0;
    END

IF (OBJECT_ID(N'ESTAT.nrg_cb_pem_Removed', N'U') IS NULL)
    BEGIN
        SELECT t.*, CAST(NULL AS DATETIME2(3)) AS RemovedAtUtc, CAST(NULL AS VARCHAR(20)) AS RemovedReason
            INTO ESTAT.nrg_cb_pem_Removed
            FROM ESTAT.nrg_cb_pem AS t
            WHERE 1 = 0
        UNION ALL
        SELECT t.*, CAST(NULL AS DATETIME2(3)) AS RemovedAtUtc, CAST(NULL AS VARCHAR(20)) AS RemovedReason
            FROM ESTAT.nrg_cb_pem AS t
            WHERE 1 = 0;
    END

DECLARE @Bad NVARCHAR(1000);

SELECT @Bad = STRING_AGG(x.TableName, N', ')
    FROM (
        VALUES (N'ESTAT.nrg_cb_gasm'), (N'ESTAT.nrg_ti_gasm'), (N'ESTAT.nrg_te_gasm'), (N'ESTAT.nrg_cb_pem')
    ) AS x (TableName)
        CROSS APPLY (
            SELECT COUNT(*) AS N
                FROM sys.columns AS c
                WHERE c.object_id = OBJECT_ID(x.TableName)
        ) AS b
        CROSS APPLY (
            SELECT COUNT(*) AS N
                FROM sys.columns AS c
                WHERE c.object_id = OBJECT_ID(x.TableName + N'_Removed')
        ) AS r
    WHERE r.N <> b.N + 2;

IF (@Bad IS NOT NULL)
    BEGIN
        RAISERROR(N'H1 part 2 refused: the _Removed archive of %s does not have its table''s columns + 2; inspect it. Nothing was deleted.', 16, 1, @Bad);
        SET NOEXEC ON;
    END

SET @Bad = NULL;

SELECT @Bad = STRING_AGG(x.TableName, N', ')
    FROM (
        VALUES (N'ESTAT.nrg_cb_gasm'), (N'ESTAT.nrg_ti_gasm'), (N'ESTAT.nrg_te_gasm'), (N'ESTAT.nrg_cb_pem')
    ) AS x (TableName)
    WHERE COLUMNPROPERTY(OBJECT_ID(x.TableName + N'_Removed'), N'Id', 'IsIdentity') = 1;

IF (@Bad IS NOT NULL)
    BEGIN
        RAISERROR(N'H1 part 2 refused: the _Removed archive of %s carries the IDENTITY on Id and holds rows, so Part 3 cannot archive into it (Msg 8101); inspect it. Nothing was deleted.', 16, 1, @Bad);
        SET NOEXEC ON;
    END
GO

-- -------------------------------------------------------------------------------------
-- Part 3a. ESTAT.nrg_cb_gasm (130,842 rows)
-- -------------------------------------------------------------------------------------
SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @y                 INT,
        @yMax              INT,
        @Rows              BIGINT,
        @Unres             BIGINT,
        @Coded             BIGINT       = 0,
        @Removed           BIGINT       = 0,
        @MaxRemoveFraction DECIMAL(9,6) = 0.05,
        @Bad               NVARCHAR(MAX),
        @Msg               NVARCHAR(2048);

BEGIN TRY
    IF (EXISTS (
            SELECT 1
                FROM sys.indexes
                WHERE object_id = OBJECT_ID(N'ESTAT.nrg_cb_gasm')
                  AND name = N'UX_nrg_cb_gasm_NaturalKey'
        ))
        BEGIN
            PRINT N'H1 nrg_cb_gasm: already keyed on codes (UX_nrg_cb_gasm_NaturalKey exists); skipped.';
        END
    ELSE
        BEGIN
            -- 3. Codes from labels, one TimeYear per statement.
            SELECT @y = MIN(t.TimeYear),
                   @yMax = MAX(t.TimeYear)
                FROM ESTAT.nrg_cb_gasm AS t;

            WHILE (@y <= @yMax)
                BEGIN
                    UPDATE t
                        SET t.FreqCode = m1.Code,
                            t.NrgBalCode = m2.Code,
                            t.SiecCode = m3.Code,
                            t.UnitCode = m4.Code,
                            t.GeoCode = m5.Code
                        FROM ESTAT.nrg_cb_gasm AS t
                            LEFT JOIN #EurostatH1Map AS m1
                                ON  m1.DatasetCode = 'nrg_cb_gasm'
                                AND m1.DimensionId = 'freq'
                                AND m1.LabelEn = t.TimeFrequency
                            LEFT JOIN #EurostatH1Map AS m2
                                ON  m2.DatasetCode = 'nrg_cb_gasm'
                                AND m2.DimensionId = 'nrg_bal'
                                AND m2.LabelEn = t.EnergyBalance
                            LEFT JOIN #EurostatH1Map AS m3
                                ON  m3.DatasetCode = 'nrg_cb_gasm'
                                AND m3.DimensionId = 'siec'
                                AND m3.LabelEn = t.SIEC
                            LEFT JOIN #EurostatH1Map AS m4
                                ON  m4.DatasetCode = 'nrg_cb_gasm'
                                AND m4.DimensionId = 'unit'
                                AND m4.LabelEn = t.UnitOfMeasure
                            LEFT JOIN #EurostatH1Map AS m5
                                ON  m5.DatasetCode = 'nrg_cb_gasm'
                                AND m5.DimensionId = 'geo'
                                AND m5.LabelEn = t.GeopiliticalEntity
                        WHERE t.TimeYear = @y
                          AND (t.FreqCode IS NULL OR t.NrgBalCode IS NULL OR t.SiecCode IS NULL OR t.UnitCode IS NULL OR t.GeoCode IS NULL);

                    SET @Coded += @@ROWCOUNT;
                    SET @y += 1;
                END

            -- 4. Unresolved rows: every such label approved, <= 5% of the table.
            SET @Bad = NULL;

            SELECT @Bad = STRING_AGG(CAST(CONCAT(x.Col, N' = "', ISNULL(x.Label, N'(NULL)'), N'"') AS NVARCHAR(MAX)), N'; ')
                FROM (
                    SELECT DISTINCT v.Col, v.Label
                        FROM ESTAT.nrg_cb_gasm AS t
                            CROSS APPLY (
                                VALUES (N'TimeFrequency', t.TimeFrequency, t.FreqCode),
                                       (N'EnergyBalance', t.EnergyBalance, t.NrgBalCode),
                                       (N'SIEC', t.SIEC, t.SiecCode),
                                       (N'UnitOfMeasure', t.UnitOfMeasure, t.UnitCode),
                                       (N'GeopiliticalEntity', t.GeopiliticalEntity, t.GeoCode)
                            ) AS v (Col, Label, Code)
                        WHERE (t.FreqCode IS NULL OR t.NrgBalCode IS NULL OR t.SiecCode IS NULL OR t.UnitCode IS NULL OR t.GeoCode IS NULL)
                          AND v.Code IS NULL
                          AND NOT EXISTS (
                                SELECT 1
                                    FROM #EurostatH1Approved AS a
                                    WHERE a.TableName = N'nrg_cb_gasm'
                                      AND a.LabelColumn = v.Col
                                      AND a.Label = v.Label
                              )
                ) AS x;

            IF (@Bad IS NOT NULL)
                BEGIN
                    SET @Msg = CONCAT(N'H1 nrg_cb_gasm refused: label(s) that resolve to no code and are NOT approved: ', LEFT(@Bad, 1200),
                                      N'. Codes were set on the other rows; nothing was deleted.');
                    THROW 51660, @Msg, 1;
                END

            SELECT @Rows = COUNT_BIG(*),
                   @Unres = ISNULL(SUM(CASE WHEN t.FreqCode IS NULL OR t.NrgBalCode IS NULL OR t.SiecCode IS NULL OR t.UnitCode IS NULL OR t.GeoCode IS NULL THEN 1 ELSE 0 END), 0)
                FROM ESTAT.nrg_cb_gasm AS t;

            IF (CAST(@Unres AS DECIMAL(19,2)) > @MaxRemoveFraction * @Rows)
                BEGIN
                    SET @Msg = CONCAT(N'H1 nrg_cb_gasm refused: ', @Unres, N' of ', @Rows, N' rows are unresolved (more than 5%). Nothing was deleted.');
                    THROW 51662, @Msg, 1;
                END

            SELECT @y = MIN(t.TimeYear),
                   @yMax = MAX(t.TimeYear)
                FROM ESTAT.nrg_cb_gasm AS t
                WHERE t.FreqCode IS NULL OR t.NrgBalCode IS NULL OR t.SiecCode IS NULL OR t.UnitCode IS NULL OR t.GeoCode IS NULL;

            WHILE (@y <= @yMax)
                BEGIN
                    BEGIN TRANSACTION;

                    DELETE t
                        OUTPUT deleted.*, SYSUTCDATETIME(), 'StaleLabel'
                            INTO ESTAT.nrg_cb_gasm_Removed
                        FROM ESTAT.nrg_cb_gasm AS t
                        WHERE t.TimeYear = @y
                          AND (t.FreqCode IS NULL OR t.NrgBalCode IS NULL OR t.SiecCode IS NULL OR t.UnitCode IS NULL OR t.GeoCode IS NULL);

                    SET @Removed += @@ROWCOUNT;

                    COMMIT TRANSACTION;

                    SET @y += 1;
                END

            -- 5. The code key must be unique.
            SET @Bad = NULL;

            SELECT @Bad = STRING_AGG(CAST(CONCAT(x.TimeYear, N'-', x.TimeMonth, N' ', x.FreqCode, N'.', x.NrgBalCode, N'.', x.SiecCode, N'.', x.UnitCode, N'.', x.GeoCode, N' x', x.N) AS NVARCHAR(MAX)), N'; ')
                FROM (
                    SELECT TOP (10) t.TimeYear, t.TimeMonth, t.FreqCode, t.NrgBalCode, t.SiecCode, t.UnitCode, t.GeoCode, COUNT_BIG(*) AS N
                        FROM ESTAT.nrg_cb_gasm AS t
                        GROUP BY t.TimeYear, t.TimeMonth, t.FreqCode, t.NrgBalCode, t.SiecCode, t.UnitCode, t.GeoCode
                        HAVING COUNT_BIG(*) > 1
                        ORDER BY t.TimeYear, t.TimeMonth
                ) AS x;

            IF (@Bad IS NOT NULL)
                BEGIN
                    SET @Msg = CONCAT(N'H1 nrg_cb_gasm refused: (TimeYear, TimeMonth, codes) is not unique: ', LEFT(@Bad, 1200), N'.');
                    THROW 51661, @Msg, 1;
                END

            -- 6. NOT NULL codes and the unique code key, together.
            BEGIN TRANSACTION;

            ALTER TABLE ESTAT.nrg_cb_gasm ALTER COLUMN FreqCode VARCHAR(20) NOT NULL;
            ALTER TABLE ESTAT.nrg_cb_gasm ALTER COLUMN NrgBalCode VARCHAR(20) NOT NULL;
            ALTER TABLE ESTAT.nrg_cb_gasm ALTER COLUMN SiecCode VARCHAR(20) NOT NULL;
            ALTER TABLE ESTAT.nrg_cb_gasm ALTER COLUMN UnitCode VARCHAR(20) NOT NULL;
            ALTER TABLE ESTAT.nrg_cb_gasm ALTER COLUMN GeoCode VARCHAR(20) NOT NULL;

            CREATE UNIQUE NONCLUSTERED INDEX UX_nrg_cb_gasm_NaturalKey
                ON ESTAT.nrg_cb_gasm (TimeYear, TimeMonth, FreqCode, NrgBalCode, SiecCode, UnitCode, GeoCode);

            COMMIT TRANSACTION;

            PRINT CONCAT(N'H1 nrg_cb_gasm: codes set on ', @Coded, N' row(s); ', @Removed,
                         N' unresolved row(s) archived to ESTAT.nrg_cb_gasm_Removed and deleted; UX_nrg_cb_gasm_NaturalKey created.');
        END

    IF (NOT EXISTS (
            SELECT 1
                FROM sys.indexes
                WHERE object_id = OBJECT_ID(N'ESTAT.nrg_cb_gasm')
                  AND name = N'IX_nrg_cb_gasm_dlp_last_update'
        ))
        BEGIN
            CREATE NONCLUSTERED INDEX IX_nrg_cb_gasm_dlp_last_update
                ON ESTAT.nrg_cb_gasm (dlp_last_update);
        END
END TRY
BEGIN CATCH
    IF (XACT_STATE() <> 0)
        BEGIN
            ROLLBACK TRANSACTION;
        END

    SET @Msg = CONCAT(N'H1 nrg_cb_gasm FAILED (Msg ', ERROR_NUMBER(), N'): ', ERROR_MESSAGE(),
                      N' Nothing after this point runs; fix the cause and re-run (completed steps are skipped).');
    RAISERROR(N'%s', 16, 1, @Msg);
    SET NOEXEC ON;
END CATCH
GO

-- -------------------------------------------------------------------------------------
-- Part 3b. ESTAT.nrg_cb_pem (221,459 rows; the CF_NR rows are archived and deleted)
-- -------------------------------------------------------------------------------------
SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @y                 INT,
        @yMax              INT,
        @Rows              BIGINT,
        @Unres             BIGINT,
        @Coded             BIGINT       = 0,
        @Removed           BIGINT       = 0,
        @MaxRemoveFraction DECIMAL(9,6) = 0.05,
        @Bad               NVARCHAR(MAX),
        @Msg               NVARCHAR(2048);

BEGIN TRY
    IF (EXISTS (
            SELECT 1
                FROM sys.indexes
                WHERE object_id = OBJECT_ID(N'ESTAT.nrg_cb_pem')
                  AND name = N'UX_nrg_cb_pem_NaturalKey'
        ))
        BEGIN
            PRINT N'H1 nrg_cb_pem: already keyed on codes (UX_nrg_cb_pem_NaturalKey exists); skipped.';
        END
    ELSE
        BEGIN
            SELECT @y = MIN(t.TimeYear),
                   @yMax = MAX(t.TimeYear)
                FROM ESTAT.nrg_cb_pem AS t;

            WHILE (@y <= @yMax)
                BEGIN
                    UPDATE t
                        SET t.FreqCode = m1.Code,
                            t.SiecCode = m2.Code,
                            t.UnitCode = m3.Code,
                            t.GeoCode = m4.Code
                        FROM ESTAT.nrg_cb_pem AS t
                            LEFT JOIN #EurostatH1Map AS m1
                                ON  m1.DatasetCode = 'nrg_cb_pem'
                                AND m1.DimensionId = 'freq'
                                AND m1.LabelEn = t.TimeFrequency
                            LEFT JOIN #EurostatH1Map AS m2
                                ON  m2.DatasetCode = 'nrg_cb_pem'
                                AND m2.DimensionId = 'siec'
                                AND m2.LabelEn = t.SIEC
                            LEFT JOIN #EurostatH1Map AS m3
                                ON  m3.DatasetCode = 'nrg_cb_pem'
                                AND m3.DimensionId = 'unit'
                                AND m3.LabelEn = t.UnitOfMeasure
                            LEFT JOIN #EurostatH1Map AS m4
                                ON  m4.DatasetCode = 'nrg_cb_pem'
                                AND m4.DimensionId = 'geo'
                                AND m4.LabelEn = t.GeopiliticalEntity
                        WHERE t.TimeYear = @y
                          AND (t.FreqCode IS NULL OR t.SiecCode IS NULL OR t.UnitCode IS NULL OR t.GeoCode IS NULL);

                    SET @Coded += @@ROWCOUNT;
                    SET @y += 1;
                END

            SET @Bad = NULL;

            SELECT @Bad = STRING_AGG(CAST(CONCAT(x.Col, N' = "', ISNULL(x.Label, N'(NULL)'), N'"') AS NVARCHAR(MAX)), N'; ')
                FROM (
                    SELECT DISTINCT v.Col, v.Label
                        FROM ESTAT.nrg_cb_pem AS t
                            CROSS APPLY (
                                VALUES (N'TimeFrequency', t.TimeFrequency, t.FreqCode),
                                       (N'SIEC', t.SIEC, t.SiecCode),
                                       (N'UnitOfMeasure', t.UnitOfMeasure, t.UnitCode),
                                       (N'GeopiliticalEntity', t.GeopiliticalEntity, t.GeoCode)
                            ) AS v (Col, Label, Code)
                        WHERE (t.FreqCode IS NULL OR t.SiecCode IS NULL OR t.UnitCode IS NULL OR t.GeoCode IS NULL)
                          AND v.Code IS NULL
                          AND NOT EXISTS (
                                SELECT 1
                                    FROM #EurostatH1Approved AS a
                                    WHERE a.TableName = N'nrg_cb_pem'
                                      AND a.LabelColumn = v.Col
                                      AND a.Label = v.Label
                              )
                ) AS x;

            IF (@Bad IS NOT NULL)
                BEGIN
                    SET @Msg = CONCAT(N'H1 nrg_cb_pem refused: label(s) that resolve to no code and are NOT approved: ', LEFT(@Bad, 1200),
                                      N'. Codes were set on the other rows; nothing was deleted.');
                    THROW 51660, @Msg, 1;
                END

            SELECT @Rows = COUNT_BIG(*),
                   @Unres = ISNULL(SUM(CASE WHEN t.FreqCode IS NULL OR t.SiecCode IS NULL OR t.UnitCode IS NULL OR t.GeoCode IS NULL THEN 1 ELSE 0 END), 0)
                FROM ESTAT.nrg_cb_pem AS t;

            IF (CAST(@Unres AS DECIMAL(19,2)) > @MaxRemoveFraction * @Rows)
                BEGIN
                    SET @Msg = CONCAT(N'H1 nrg_cb_pem refused: ', @Unres, N' of ', @Rows, N' rows are unresolved (more than 5%). Nothing was deleted.');
                    THROW 51662, @Msg, 1;
                END

            SELECT @y = MIN(t.TimeYear),
                   @yMax = MAX(t.TimeYear)
                FROM ESTAT.nrg_cb_pem AS t
                WHERE t.FreqCode IS NULL OR t.SiecCode IS NULL OR t.UnitCode IS NULL OR t.GeoCode IS NULL;

            WHILE (@y <= @yMax)
                BEGIN
                    BEGIN TRANSACTION;

                    DELETE t
                        OUTPUT deleted.*, SYSUTCDATETIME(), 'StaleLabel'
                            INTO ESTAT.nrg_cb_pem_Removed
                        FROM ESTAT.nrg_cb_pem AS t
                        WHERE t.TimeYear = @y
                          AND (t.FreqCode IS NULL OR t.SiecCode IS NULL OR t.UnitCode IS NULL OR t.GeoCode IS NULL);

                    SET @Removed += @@ROWCOUNT;

                    COMMIT TRANSACTION;

                    SET @y += 1;
                END

            SET @Bad = NULL;

            SELECT @Bad = STRING_AGG(CAST(CONCAT(x.TimeYear, N'-', x.TimeMonth, N' ', x.FreqCode, N'.', x.SiecCode, N'.', x.UnitCode, N'.', x.GeoCode, N' x', x.N) AS NVARCHAR(MAX)), N'; ')
                FROM (
                    SELECT TOP (10) t.TimeYear, t.TimeMonth, t.FreqCode, t.SiecCode, t.UnitCode, t.GeoCode, COUNT_BIG(*) AS N
                        FROM ESTAT.nrg_cb_pem AS t
                        GROUP BY t.TimeYear, t.TimeMonth, t.FreqCode, t.SiecCode, t.UnitCode, t.GeoCode
                        HAVING COUNT_BIG(*) > 1
                        ORDER BY t.TimeYear, t.TimeMonth
                ) AS x;

            IF (@Bad IS NOT NULL)
                BEGIN
                    SET @Msg = CONCAT(N'H1 nrg_cb_pem refused: (TimeYear, TimeMonth, codes) is not unique: ', LEFT(@Bad, 1200), N'.');
                    THROW 51661, @Msg, 1;
                END

            BEGIN TRANSACTION;

            ALTER TABLE ESTAT.nrg_cb_pem ALTER COLUMN FreqCode VARCHAR(20) NOT NULL;
            ALTER TABLE ESTAT.nrg_cb_pem ALTER COLUMN SiecCode VARCHAR(20) NOT NULL;
            ALTER TABLE ESTAT.nrg_cb_pem ALTER COLUMN UnitCode VARCHAR(20) NOT NULL;
            ALTER TABLE ESTAT.nrg_cb_pem ALTER COLUMN GeoCode VARCHAR(20) NOT NULL;

            CREATE UNIQUE NONCLUSTERED INDEX UX_nrg_cb_pem_NaturalKey
                ON ESTAT.nrg_cb_pem (TimeYear, TimeMonth, FreqCode, SiecCode, UnitCode, GeoCode);

            COMMIT TRANSACTION;

            PRINT CONCAT(N'H1 nrg_cb_pem: codes set on ', @Coded, N' row(s); ', @Removed,
                         N' unresolved row(s) archived to ESTAT.nrg_cb_pem_Removed and deleted; UX_nrg_cb_pem_NaturalKey created.');
        END

    IF (NOT EXISTS (
            SELECT 1
                FROM sys.indexes
                WHERE object_id = OBJECT_ID(N'ESTAT.nrg_cb_pem')
                  AND name = N'IX_nrg_cb_pem_dlp_last_update'
        ))
        BEGIN
            CREATE NONCLUSTERED INDEX IX_nrg_cb_pem_dlp_last_update
                ON ESTAT.nrg_cb_pem (dlp_last_update);
        END
END TRY
BEGIN CATCH
    IF (XACT_STATE() <> 0)
        BEGIN
            ROLLBACK TRANSACTION;
        END

    SET @Msg = CONCAT(N'H1 nrg_cb_pem FAILED (Msg ', ERROR_NUMBER(), N'): ', ERROR_MESSAGE(),
                      N' Nothing after this point runs; fix the cause and re-run (completed steps are skipped).');
    RAISERROR(N'%s', 16, 1, @Msg);
    SET NOEXEC ON;
END CATCH
GO

-- -------------------------------------------------------------------------------------
-- Part 3c. ESTAT.nrg_ti_gasm (2,675,939 rows; the "South Korea" rows are archived and deleted)
-- -------------------------------------------------------------------------------------
SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @y                 INT,
        @yMax              INT,
        @Rows              BIGINT,
        @Unres             BIGINT,
        @Coded             BIGINT       = 0,
        @Removed           BIGINT       = 0,
        @MaxRemoveFraction DECIMAL(9,6) = 0.05,
        @Bad               NVARCHAR(MAX),
        @Msg               NVARCHAR(2048);

BEGIN TRY
    IF (EXISTS (
            SELECT 1
                FROM sys.indexes
                WHERE object_id = OBJECT_ID(N'ESTAT.nrg_ti_gasm')
                  AND name = N'UX_nrg_ti_gasm_NaturalKey'
        ))
        BEGIN
            PRINT N'H1 nrg_ti_gasm: already keyed on codes (UX_nrg_ti_gasm_NaturalKey exists); skipped.';
        END
    ELSE
        BEGIN
            SELECT @y = MIN(t.TimeYear),
                   @yMax = MAX(t.TimeYear)
                FROM ESTAT.nrg_ti_gasm AS t;

            WHILE (@y <= @yMax)
                BEGIN
                    UPDATE t
                        SET t.FreqCode = m1.Code,
                            t.SiecCode = m2.Code,
                            t.PartnerCode = m3.Code,
                            t.UnitCode = m4.Code,
                            t.GeoCode = m5.Code
                        FROM ESTAT.nrg_ti_gasm AS t
                            LEFT JOIN #EurostatH1Map AS m1
                                ON  m1.DatasetCode = 'nrg_ti_gasm'
                                AND m1.DimensionId = 'freq'
                                AND m1.LabelEn = t.TimeFrequency
                            LEFT JOIN #EurostatH1Map AS m2
                                ON  m2.DatasetCode = 'nrg_ti_gasm'
                                AND m2.DimensionId = 'siec'
                                AND m2.LabelEn = t.SIEC
                            LEFT JOIN #EurostatH1Map AS m3
                                ON  m3.DatasetCode = 'nrg_ti_gasm'
                                AND m3.DimensionId = 'partner'
                                AND m3.LabelEn = t.Partner
                            LEFT JOIN #EurostatH1Map AS m4
                                ON  m4.DatasetCode = 'nrg_ti_gasm'
                                AND m4.DimensionId = 'unit'
                                AND m4.LabelEn = t.UnitOfMeasure
                            LEFT JOIN #EurostatH1Map AS m5
                                ON  m5.DatasetCode = 'nrg_ti_gasm'
                                AND m5.DimensionId = 'geo'
                                AND m5.LabelEn = t.GeopiliticalEntity
                        WHERE t.TimeYear = @y
                          AND (t.FreqCode IS NULL OR t.SiecCode IS NULL OR t.PartnerCode IS NULL OR t.UnitCode IS NULL OR t.GeoCode IS NULL);

                    SET @Coded += @@ROWCOUNT;
                    SET @y += 1;

                    RAISERROR(N'H1 nrg_ti_gasm: codes resolved for every TimeYear before %d.', 0, 1, @y) WITH NOWAIT;
                END

            SET @Bad = NULL;

            SELECT @Bad = STRING_AGG(CAST(CONCAT(x.Col, N' = "', ISNULL(x.Label, N'(NULL)'), N'"') AS NVARCHAR(MAX)), N'; ')
                FROM (
                    SELECT DISTINCT v.Col, v.Label
                        FROM ESTAT.nrg_ti_gasm AS t
                            CROSS APPLY (
                                VALUES (N'TimeFrequency', t.TimeFrequency, t.FreqCode),
                                       (N'SIEC', t.SIEC, t.SiecCode),
                                       (N'Partner', t.Partner, t.PartnerCode),
                                       (N'UnitOfMeasure', t.UnitOfMeasure, t.UnitCode),
                                       (N'GeopiliticalEntity', t.GeopiliticalEntity, t.GeoCode)
                            ) AS v (Col, Label, Code)
                        WHERE (t.FreqCode IS NULL OR t.SiecCode IS NULL OR t.PartnerCode IS NULL OR t.UnitCode IS NULL OR t.GeoCode IS NULL)
                          AND v.Code IS NULL
                          AND NOT EXISTS (
                                SELECT 1
                                    FROM #EurostatH1Approved AS a
                                    WHERE a.TableName = N'nrg_ti_gasm'
                                      AND a.LabelColumn = v.Col
                                      AND a.Label = v.Label
                              )
                ) AS x;

            IF (@Bad IS NOT NULL)
                BEGIN
                    SET @Msg = CONCAT(N'H1 nrg_ti_gasm refused: label(s) that resolve to no code and are NOT approved: ', LEFT(@Bad, 1200),
                                      N'. Codes were set on the other rows; nothing was deleted.');
                    THROW 51660, @Msg, 1;
                END

            SELECT @Rows = COUNT_BIG(*),
                   @Unres = ISNULL(SUM(CASE WHEN t.FreqCode IS NULL OR t.SiecCode IS NULL OR t.PartnerCode IS NULL OR t.UnitCode IS NULL OR t.GeoCode IS NULL THEN 1 ELSE 0 END), 0)
                FROM ESTAT.nrg_ti_gasm AS t;

            IF (CAST(@Unres AS DECIMAL(19,2)) > @MaxRemoveFraction * @Rows)
                BEGIN
                    SET @Msg = CONCAT(N'H1 nrg_ti_gasm refused: ', @Unres, N' of ', @Rows, N' rows are unresolved (more than 5%). Nothing was deleted.');
                    THROW 51662, @Msg, 1;
                END

            SELECT @y = MIN(t.TimeYear),
                   @yMax = MAX(t.TimeYear)
                FROM ESTAT.nrg_ti_gasm AS t
                WHERE t.FreqCode IS NULL OR t.SiecCode IS NULL OR t.PartnerCode IS NULL OR t.UnitCode IS NULL OR t.GeoCode IS NULL;

            WHILE (@y <= @yMax)
                BEGIN
                    BEGIN TRANSACTION;

                    DELETE t
                        OUTPUT deleted.*, SYSUTCDATETIME(), 'StaleLabel'
                            INTO ESTAT.nrg_ti_gasm_Removed
                        FROM ESTAT.nrg_ti_gasm AS t
                        WHERE t.TimeYear = @y
                          AND (t.FreqCode IS NULL OR t.SiecCode IS NULL OR t.PartnerCode IS NULL OR t.UnitCode IS NULL OR t.GeoCode IS NULL);

                    SET @Removed += @@ROWCOUNT;

                    COMMIT TRANSACTION;

                    SET @y += 1;
                END

            SET @Bad = NULL;

            SELECT @Bad = STRING_AGG(CAST(CONCAT(x.TimeYear, N'-', x.TimeMonth, N' ', x.FreqCode, N'.', x.SiecCode, N'.', x.PartnerCode, N'.', x.UnitCode, N'.', x.GeoCode, N' x', x.N) AS NVARCHAR(MAX)), N'; ')
                FROM (
                    SELECT TOP (10) t.TimeYear, t.TimeMonth, t.FreqCode, t.SiecCode, t.PartnerCode, t.UnitCode, t.GeoCode, COUNT_BIG(*) AS N
                        FROM ESTAT.nrg_ti_gasm AS t
                        GROUP BY t.TimeYear, t.TimeMonth, t.FreqCode, t.SiecCode, t.PartnerCode, t.UnitCode, t.GeoCode
                        HAVING COUNT_BIG(*) > 1
                        ORDER BY t.TimeYear, t.TimeMonth
                ) AS x;

            IF (@Bad IS NOT NULL)
                BEGIN
                    SET @Msg = CONCAT(N'H1 nrg_ti_gasm refused: (TimeYear, TimeMonth, codes) is not unique: ', LEFT(@Bad, 1200), N'.');
                    THROW 51661, @Msg, 1;
                END

            BEGIN TRANSACTION;

            ALTER TABLE ESTAT.nrg_ti_gasm ALTER COLUMN FreqCode VARCHAR(20) NOT NULL;
            ALTER TABLE ESTAT.nrg_ti_gasm ALTER COLUMN SiecCode VARCHAR(20) NOT NULL;
            ALTER TABLE ESTAT.nrg_ti_gasm ALTER COLUMN PartnerCode VARCHAR(20) NOT NULL;
            ALTER TABLE ESTAT.nrg_ti_gasm ALTER COLUMN UnitCode VARCHAR(20) NOT NULL;
            ALTER TABLE ESTAT.nrg_ti_gasm ALTER COLUMN GeoCode VARCHAR(20) NOT NULL;

            CREATE UNIQUE NONCLUSTERED INDEX UX_nrg_ti_gasm_NaturalKey
                ON ESTAT.nrg_ti_gasm (TimeYear, TimeMonth, FreqCode, SiecCode, PartnerCode, UnitCode, GeoCode);

            COMMIT TRANSACTION;

            PRINT CONCAT(N'H1 nrg_ti_gasm: codes set on ', @Coded, N' row(s); ', @Removed,
                         N' unresolved row(s) archived to ESTAT.nrg_ti_gasm_Removed and deleted; UX_nrg_ti_gasm_NaturalKey created.');
        END

    IF (NOT EXISTS (
            SELECT 1
                FROM sys.indexes
                WHERE object_id = OBJECT_ID(N'ESTAT.nrg_ti_gasm')
                  AND name = N'IX_nrg_ti_gasm_dlp_last_update'
        ))
        BEGIN
            CREATE NONCLUSTERED INDEX IX_nrg_ti_gasm_dlp_last_update
                ON ESTAT.nrg_ti_gasm (dlp_last_update);
        END
END TRY
BEGIN CATCH
    IF (XACT_STATE() <> 0)
        BEGIN
            ROLLBACK TRANSACTION;
        END

    SET @Msg = CONCAT(N'H1 nrg_ti_gasm FAILED (Msg ', ERROR_NUMBER(), N'): ', ERROR_MESSAGE(),
                      N' Nothing after this point runs; fix the cause and re-run (completed steps are skipped).');
    RAISERROR(N'%s', 16, 1, @Msg);
    SET NOEXEC ON;
END CATCH
GO

-- -------------------------------------------------------------------------------------
-- Part 3d. ESTAT.nrg_te_gasm (2,488,331 rows; the "South Korea" rows are archived and deleted)
-- -------------------------------------------------------------------------------------
SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @y                 INT,
        @yMax              INT,
        @Rows              BIGINT,
        @Unres             BIGINT,
        @Coded             BIGINT       = 0,
        @Removed           BIGINT       = 0,
        @MaxRemoveFraction DECIMAL(9,6) = 0.05,
        @Bad               NVARCHAR(MAX),
        @Msg               NVARCHAR(2048);

BEGIN TRY
    IF (EXISTS (
            SELECT 1
                FROM sys.indexes
                WHERE object_id = OBJECT_ID(N'ESTAT.nrg_te_gasm')
                  AND name = N'UX_nrg_te_gasm_NaturalKey'
        ))
        BEGIN
            PRINT N'H1 nrg_te_gasm: already keyed on codes (UX_nrg_te_gasm_NaturalKey exists); skipped.';
        END
    ELSE
        BEGIN
            SELECT @y = MIN(t.TimeYear),
                   @yMax = MAX(t.TimeYear)
                FROM ESTAT.nrg_te_gasm AS t;

            WHILE (@y <= @yMax)
                BEGIN
                    UPDATE t
                        SET t.FreqCode = m1.Code,
                            t.SiecCode = m2.Code,
                            t.PartnerCode = m3.Code,
                            t.UnitCode = m4.Code,
                            t.GeoCode = m5.Code
                        FROM ESTAT.nrg_te_gasm AS t
                            LEFT JOIN #EurostatH1Map AS m1
                                ON  m1.DatasetCode = 'nrg_te_gasm'
                                AND m1.DimensionId = 'freq'
                                AND m1.LabelEn = t.TimeFrequency
                            LEFT JOIN #EurostatH1Map AS m2
                                ON  m2.DatasetCode = 'nrg_te_gasm'
                                AND m2.DimensionId = 'siec'
                                AND m2.LabelEn = t.SIEC
                            LEFT JOIN #EurostatH1Map AS m3
                                ON  m3.DatasetCode = 'nrg_te_gasm'
                                AND m3.DimensionId = 'partner'
                                AND m3.LabelEn = t.Partner
                            LEFT JOIN #EurostatH1Map AS m4
                                ON  m4.DatasetCode = 'nrg_te_gasm'
                                AND m4.DimensionId = 'unit'
                                AND m4.LabelEn = t.UnitOfMeasure
                            LEFT JOIN #EurostatH1Map AS m5
                                ON  m5.DatasetCode = 'nrg_te_gasm'
                                AND m5.DimensionId = 'geo'
                                AND m5.LabelEn = t.GeopiliticalEntity
                        WHERE t.TimeYear = @y
                          AND (t.FreqCode IS NULL OR t.SiecCode IS NULL OR t.PartnerCode IS NULL OR t.UnitCode IS NULL OR t.GeoCode IS NULL);

                    SET @Coded += @@ROWCOUNT;
                    SET @y += 1;

                    RAISERROR(N'H1 nrg_te_gasm: codes resolved for every TimeYear before %d.', 0, 1, @y) WITH NOWAIT;
                END

            SET @Bad = NULL;

            SELECT @Bad = STRING_AGG(CAST(CONCAT(x.Col, N' = "', ISNULL(x.Label, N'(NULL)'), N'"') AS NVARCHAR(MAX)), N'; ')
                FROM (
                    SELECT DISTINCT v.Col, v.Label
                        FROM ESTAT.nrg_te_gasm AS t
                            CROSS APPLY (
                                VALUES (N'TimeFrequency', t.TimeFrequency, t.FreqCode),
                                       (N'SIEC', t.SIEC, t.SiecCode),
                                       (N'Partner', t.Partner, t.PartnerCode),
                                       (N'UnitOfMeasure', t.UnitOfMeasure, t.UnitCode),
                                       (N'GeopiliticalEntity', t.GeopiliticalEntity, t.GeoCode)
                            ) AS v (Col, Label, Code)
                        WHERE (t.FreqCode IS NULL OR t.SiecCode IS NULL OR t.PartnerCode IS NULL OR t.UnitCode IS NULL OR t.GeoCode IS NULL)
                          AND v.Code IS NULL
                          AND NOT EXISTS (
                                SELECT 1
                                    FROM #EurostatH1Approved AS a
                                    WHERE a.TableName = N'nrg_te_gasm'
                                      AND a.LabelColumn = v.Col
                                      AND a.Label = v.Label
                              )
                ) AS x;

            IF (@Bad IS NOT NULL)
                BEGIN
                    SET @Msg = CONCAT(N'H1 nrg_te_gasm refused: label(s) that resolve to no code and are NOT approved: ', LEFT(@Bad, 1200),
                                      N'. Codes were set on the other rows; nothing was deleted.');
                    THROW 51660, @Msg, 1;
                END

            SELECT @Rows = COUNT_BIG(*),
                   @Unres = ISNULL(SUM(CASE WHEN t.FreqCode IS NULL OR t.SiecCode IS NULL OR t.PartnerCode IS NULL OR t.UnitCode IS NULL OR t.GeoCode IS NULL THEN 1 ELSE 0 END), 0)
                FROM ESTAT.nrg_te_gasm AS t;

            IF (CAST(@Unres AS DECIMAL(19,2)) > @MaxRemoveFraction * @Rows)
                BEGIN
                    SET @Msg = CONCAT(N'H1 nrg_te_gasm refused: ', @Unres, N' of ', @Rows, N' rows are unresolved (more than 5%). Nothing was deleted.');
                    THROW 51662, @Msg, 1;
                END

            SELECT @y = MIN(t.TimeYear),
                   @yMax = MAX(t.TimeYear)
                FROM ESTAT.nrg_te_gasm AS t
                WHERE t.FreqCode IS NULL OR t.SiecCode IS NULL OR t.PartnerCode IS NULL OR t.UnitCode IS NULL OR t.GeoCode IS NULL;

            WHILE (@y <= @yMax)
                BEGIN
                    BEGIN TRANSACTION;

                    DELETE t
                        OUTPUT deleted.*, SYSUTCDATETIME(), 'StaleLabel'
                            INTO ESTAT.nrg_te_gasm_Removed
                        FROM ESTAT.nrg_te_gasm AS t
                        WHERE t.TimeYear = @y
                          AND (t.FreqCode IS NULL OR t.SiecCode IS NULL OR t.PartnerCode IS NULL OR t.UnitCode IS NULL OR t.GeoCode IS NULL);

                    SET @Removed += @@ROWCOUNT;

                    COMMIT TRANSACTION;

                    SET @y += 1;
                END

            SET @Bad = NULL;

            SELECT @Bad = STRING_AGG(CAST(CONCAT(x.TimeYear, N'-', x.TimeMonth, N' ', x.FreqCode, N'.', x.SiecCode, N'.', x.PartnerCode, N'.', x.UnitCode, N'.', x.GeoCode, N' x', x.N) AS NVARCHAR(MAX)), N'; ')
                FROM (
                    SELECT TOP (10) t.TimeYear, t.TimeMonth, t.FreqCode, t.SiecCode, t.PartnerCode, t.UnitCode, t.GeoCode, COUNT_BIG(*) AS N
                        FROM ESTAT.nrg_te_gasm AS t
                        GROUP BY t.TimeYear, t.TimeMonth, t.FreqCode, t.SiecCode, t.PartnerCode, t.UnitCode, t.GeoCode
                        HAVING COUNT_BIG(*) > 1
                        ORDER BY t.TimeYear, t.TimeMonth
                ) AS x;

            IF (@Bad IS NOT NULL)
                BEGIN
                    SET @Msg = CONCAT(N'H1 nrg_te_gasm refused: (TimeYear, TimeMonth, codes) is not unique: ', LEFT(@Bad, 1200), N'.');
                    THROW 51661, @Msg, 1;
                END

            BEGIN TRANSACTION;

            ALTER TABLE ESTAT.nrg_te_gasm ALTER COLUMN FreqCode VARCHAR(20) NOT NULL;
            ALTER TABLE ESTAT.nrg_te_gasm ALTER COLUMN SiecCode VARCHAR(20) NOT NULL;
            ALTER TABLE ESTAT.nrg_te_gasm ALTER COLUMN PartnerCode VARCHAR(20) NOT NULL;
            ALTER TABLE ESTAT.nrg_te_gasm ALTER COLUMN UnitCode VARCHAR(20) NOT NULL;
            ALTER TABLE ESTAT.nrg_te_gasm ALTER COLUMN GeoCode VARCHAR(20) NOT NULL;

            CREATE UNIQUE NONCLUSTERED INDEX UX_nrg_te_gasm_NaturalKey
                ON ESTAT.nrg_te_gasm (TimeYear, TimeMonth, FreqCode, SiecCode, PartnerCode, UnitCode, GeoCode);

            COMMIT TRANSACTION;

            PRINT CONCAT(N'H1 nrg_te_gasm: codes set on ', @Coded, N' row(s); ', @Removed,
                         N' unresolved row(s) archived to ESTAT.nrg_te_gasm_Removed and deleted; UX_nrg_te_gasm_NaturalKey created.');
        END

    IF (NOT EXISTS (
            SELECT 1
                FROM sys.indexes
                WHERE object_id = OBJECT_ID(N'ESTAT.nrg_te_gasm')
                  AND name = N'IX_nrg_te_gasm_dlp_last_update'
        ))
        BEGIN
            CREATE NONCLUSTERED INDEX IX_nrg_te_gasm_dlp_last_update
                ON ESTAT.nrg_te_gasm (dlp_last_update);
        END
END TRY
BEGIN CATCH
    IF (XACT_STATE() <> 0)
        BEGIN
            ROLLBACK TRANSACTION;
        END

    SET @Msg = CONCAT(N'H1 nrg_te_gasm FAILED (Msg ', ERROR_NUMBER(), N'): ', ERROR_MESSAGE(),
                      N' Nothing after this point runs; fix the cause and re-run (completed steps are skipped).');
    RAISERROR(N'%s', 16, 1, @Msg);
    SET NOEXEC ON;
END CATCH
GO

-- -------------------------------------------------------------------------------------
-- Part 4. Gate: the patched procs MERGE on the code key, so they are installed only when
-- all four tables carry it.
-- -------------------------------------------------------------------------------------
IF ((
        SELECT COUNT(*)
            FROM sys.indexes AS i
            WHERE i.is_unique = 1
              AND ((i.object_id = OBJECT_ID(N'ESTAT.nrg_cb_gasm') AND i.name = N'UX_nrg_cb_gasm_NaturalKey')
                OR (i.object_id = OBJECT_ID(N'ESTAT.nrg_ti_gasm') AND i.name = N'UX_nrg_ti_gasm_NaturalKey')
                OR (i.object_id = OBJECT_ID(N'ESTAT.nrg_te_gasm') AND i.name = N'UX_nrg_te_gasm_NaturalKey')
                OR (i.object_id = OBJECT_ID(N'ESTAT.nrg_cb_pem') AND i.name = N'UX_nrg_cb_pem_NaturalKey'))
    ) <> 4)
    BEGIN
        RAISERROR(N'H1 part 4: not all four tables carry UX_<table>_NaturalKey; the legacy procs were NOT patched.', 16, 1);
        SET NOEXEC ON;
    END
GO

-- -------------------------------------------------------------------------------------
-- Part 5a. P8 patch of staging.usp_API_Eurostat_nrg_cb_gasm_Process.
-- Body: production's definition captured 2026-12-16 (sys.sql_modules), kept in its original
-- layout so it diffs against the capture. Changed and added lines are marked "DLP".
-- -------------------------------------------------------------------------------------
CREATE OR ALTER PROCEDURE [staging].[usp_API_Eurostat_nrg_cb_gasm_Process]
AS
BEGIN

	--RETURN;

	SET NOCOUNT ON;
	SET XACT_ABORT ON;

	DECLARE @API_Log_Id INT = 0,
			@API_Id INT = 37

	-- DLP 2026-12-16 (Eurostat H1, design §9.5 P8): ESTAT.nrg_cb_gasm is keyed on CODES
	-- (UX_nrg_cb_gasm_NaturalKey). Every staged label is resolved to its code through
	-- Eurostat.arm.DimensionCode; a label that does not resolve to exactly one code fails the
	-- run loudly (51670) before anything is written. dlp_last_update is never touched, so
	-- Mako.DLP.merge_eurostat resumes correctly after a rollback (§9.7).
	DECLARE @Unresolved NVARCHAR(1000),		-- DLP
			@Msg NVARCHAR(2048),			-- DLP
			@CleanStart DATETIME2(0),		-- DLP
			@Cleaned INT					-- DLP

	WHILE EXISTS (SELECT TOP (1) 1 FROM vendor.API_Info_Log WHERE API_Id = @API_Id AND IsComplete = 1 AND IsProcessed = 0 AND Id > @API_Log_Id)
		BEGIN
			SELECT TOP (1) @API_Log_Id = Id
				FROM vendor.API_Info_Log
				WHERE API_Id = @API_Id AND IsComplete = 1 AND IsProcessed = 0 AND Id > @API_Log_Id
				ORDER BY Id ASC

			-- DLP: every staged label must resolve to exactly one code.
			SET @Unresolved = NULL;

			SELECT @Unresolved = STRING_AGG(CONCAT(x.Col, N'=', x.Label), N'; ')
				FROM (
					SELECT DISTINCT TOP (10) v.Col, v.Label
						FROM staging.API_Eurostat_nrg_cb_gasm AS S
							CROSS APPLY (
								VALUES (N'freq', 'freq', S.freq),
									   (N'nrg_bal', 'nrg_bal', S.nrg_bal),
									   (N'siec', 'siec', S.siec),
									   (N'unit', 'unit', S.unit),
									   (N'geo', 'geo', S.geo)
							) AS v (Col, DimId, Label)
						WHERE S.API_Log_Id = @API_Log_Id
						  AND (
								SELECT COUNT(*)
									FROM Eurostat.arm.DimensionCode AS C
									WHERE C.DatasetCode = 'nrg_cb_gasm'
									  AND C.DimensionId = v.DimId
									  AND C.LabelEn = v.Label
							  ) <> 1
				) AS x;

			IF (@Unresolved IS NOT NULL)
				BEGIN
					SET @Msg = CONCAT(N'staging.usp_API_Eurostat_nrg_cb_gasm_Process: API_Log_Id ', @API_Log_Id,
									  N' has label(s) that do not resolve to exactly one code in Eurostat.arm.DimensionCode: ', @Unresolved,
									  N'. Nothing was written; the run after the DLP loader has seen the label succeeds.');
					THROW 51670, @Msg, 1;
				END

			-- DLP: Src resolves labels to codes and keeps one row per code key (the newest staged).
			;WITH Src AS (
				SELECT	R.RecordDate,
						R.API_Log_Id,
						R.freq,
						R.nrg_bal,
						R.siec,
						R.unit,
						R.geo,
						R.time_year,
						R.time_month,
						R.value,
						R.FreqCode,
						R.NrgBalCode,
						R.SiecCode,
						R.UnitCode,
						R.GeoCode
					FROM (
						SELECT	S.RecordDate,
								S.API_Log_Id,
								S.freq,
								S.nrg_bal,
								S.siec,
								S.unit,
								S.geo,
								CAST(LEFT(S.time, 4) AS INT) AS time_year,
								CAST(RIGHT(S.time, 2) AS INT) AS time_month,
								S.value,
								Cf.Code AS FreqCode,
								Cb.Code AS NrgBalCode,
								Cs.Code AS SiecCode,
								Cu.Code AS UnitCode,
								Cg.Code AS GeoCode,
								ROW_NUMBER() OVER (PARTITION BY LEFT(S.time, 4), RIGHT(S.time, 2), Cf.Code, Cb.Code, Cs.Code, Cu.Code, Cg.Code
												   ORDER BY S.Id DESC) AS RN
							FROM staging.API_Eurostat_nrg_cb_gasm AS S
								JOIN Eurostat.arm.DimensionCode AS Cf
									ON  Cf.DatasetCode = 'nrg_cb_gasm'
									AND Cf.DimensionId = 'freq'
									AND Cf.LabelEn = S.freq
								JOIN Eurostat.arm.DimensionCode AS Cb
									ON  Cb.DatasetCode = 'nrg_cb_gasm'
									AND Cb.DimensionId = 'nrg_bal'
									AND Cb.LabelEn = S.nrg_bal
								JOIN Eurostat.arm.DimensionCode AS Cs
									ON  Cs.DatasetCode = 'nrg_cb_gasm'
									AND Cs.DimensionId = 'siec'
									AND Cs.LabelEn = S.siec
								JOIN Eurostat.arm.DimensionCode AS Cu
									ON  Cu.DatasetCode = 'nrg_cb_gasm'
									AND Cu.DimensionId = 'unit'
									AND Cu.LabelEn = S.unit
								JOIN Eurostat.arm.DimensionCode AS Cg
									ON  Cg.DatasetCode = 'nrg_cb_gasm'
									AND Cg.DimensionId = 'geo'
									AND Cg.LabelEn = S.geo
							WHERE S.API_Log_Id = @API_Log_Id
					) AS R
					WHERE R.RN = 1
			)
			MERGE INTO ESTAT.nrg_cb_gasm D
			USING Src S ON	S.time_year = D.TimeYear AND
							S.time_month = D.TimeMonth AND
							S.FreqCode = D.FreqCode AND			-- DLP: the code key, every dimension
							S.NrgBalCode = D.NrgBalCode AND		-- DLP
							S.SiecCode = D.SiecCode AND			-- DLP
							S.UnitCode = D.UnitCode AND			-- DLP
							S.GeoCode = D.GeoCode				-- DLP
			WHEN NOT MATCHED THEN
				INSERT (RecordDate, API_Log_Id, TimeFrequency, EnergyBalance, SIEC, UnitOfMeasure, GeopiliticalEntity, TimeYear, TimeMonth, Value,
						FreqCode, NrgBalCode, SiecCode, UnitCode, GeoCode, IsDLP)								-- DLP
				VALUES (S.RecordDate, S.API_Log_Id, S.freq, S.nrg_bal, S.siec, S.unit, S.geo, S.time_year, S.time_month, S.Value,
						S.FreqCode, S.NrgBalCode, S.SiecCode, S.UnitCode, S.GeoCode, 0)						-- DLP
			WHEN MATCHED AND (D.Value IS NULL OR S.value <> D.Value										-- DLP: NULL-safe; labels too
							  OR ISNULL(D.TimeFrequency, N'') <> S.freq COLLATE Latin1_General_BIN2
							  OR ISNULL(D.EnergyBalance, N'') <> S.nrg_bal COLLATE Latin1_General_BIN2
							  OR ISNULL(D.SIEC, N'') <> S.siec COLLATE Latin1_General_BIN2
							  OR ISNULL(D.UnitOfMeasure, N'') <> S.unit COLLATE Latin1_General_BIN2
							  OR ISNULL(D.GeopiliticalEntity, N'') <> S.geo COLLATE Latin1_General_BIN2) THEN
				UPDATE SET	Value = S.Value,
							TimeFrequency = S.freq,				-- DLP
							EnergyBalance = S.nrg_bal,			-- DLP
							SIEC = S.siec,						-- DLP
							UnitOfMeasure = S.unit,				-- DLP
							GeopiliticalEntity = S.geo,			-- DLP
							API_Log_Id = S.API_Log_Id,
							RecordDate = S.RecordDate,
							update_timestamp = GETDATE(),		-- DLP
							IsDLP = 0;							-- DLP

			UPDATE vendor.API_Info_Log
				SET IsProcessed = 1
				WHERE Id = @API_Log_Id

		END

	-- Clean up. Delete "Raw" data that iss over a month old
	-- DLP 2026-12-16 (Eurostat H1, D2): clean THIS proc's own staging table (it targeted
	-- staging.API_Eurostat_ESTAT, so staging.API_Eurostat_nrg_cb_gasm reached 43.8M rows).
	-- Bounded - 100,000-row chunks for at most 60 s per run - so the backlog drains over a few
	-- runs instead of timing out the legacy loader's 300 s call.
	SET @CleanStart = SYSDATETIME();		-- DLP
	SET @Cleaned = 1;						-- DLP

	WHILE (@Cleaned > 0 AND DATEDIFF(SECOND, @CleanStart, SYSDATETIME()) < 60)		-- DLP
		BEGIN
			DELETE TOP (100000) R
				FROM staging.API_Eurostat_nrg_cb_gasm R
						JOIN vendor.API_Info_Log A ON R.API_Log_Id = A.Id
				WHERE (A.IsProcessed = 1 AND R.RecordDate < DATEADD(WEEK, -1, GETDATE())) OR R.RecordDate < DATEADD(MONTH, -1, GETDATE());

			SET @Cleaned = @@ROWCOUNT;
		END

END
GO

-- -------------------------------------------------------------------------------------
-- Part 5b. P8 patch of staging.usp_API_Eurostat_nrg_ti_gasm_Process (original layout; "DLP"
-- marks changes). The SELECT DISTINCT source becomes one row per code key.
-- -------------------------------------------------------------------------------------
CREATE OR ALTER PROCEDURE [staging].[usp_API_Eurostat_nrg_ti_gasm_Process]
AS
BEGIN

	--RETURN;

	SET NOCOUNT ON;
	SET XACT_ABORT ON;

	DECLARE @API_Log_Id INT = 0,
			@API_Id INT = 38

	-- DLP 2026-12-16 (Eurostat H1, design §9.5 P8): keyed on CODES (UX_nrg_ti_gasm_NaturalKey);
	-- labels resolve through Eurostat.arm.DimensionCode; an unresolvable label fails the run (51670).
	DECLARE @Unresolved NVARCHAR(1000),		-- DLP
			@Msg NVARCHAR(2048)				-- DLP

	WHILE EXISTS (SELECT TOP (1) 1 FROM vendor.API_Info_Log WHERE API_Id = @API_Id AND IsComplete = 1 AND IsProcessed = 0 AND Id > @API_Log_Id)
		BEGIN
			SELECT TOP (1) @API_Log_Id = Id
				FROM vendor.API_Info_Log
				WHERE API_Id = @API_Id AND IsComplete = 1 AND IsProcessed = 0 AND Id > @API_Log_Id
				ORDER BY Id ASC

			-- DLP: every staged label must resolve to exactly one code.
			SET @Unresolved = NULL;

			SELECT @Unresolved = STRING_AGG(CONCAT(x.Col, N'=', x.Label), N'; ')
				FROM (
					SELECT DISTINCT TOP (10) v.Col, v.Label
						FROM staging.API_Eurostat_nrg_ti_gasm AS S
							CROSS APPLY (
								VALUES (N'freq', 'freq', S.freq),
									   (N'siec', 'siec', S.siec),
									   (N'partner', 'partner', S.partner),
									   (N'unit', 'unit', S.unit),
									   (N'geo', 'geo', S.geo)
							) AS v (Col, DimId, Label)
						WHERE S.API_Log_Id = @API_Log_Id
						  AND (
								SELECT COUNT(*)
									FROM Eurostat.arm.DimensionCode AS C
									WHERE C.DatasetCode = 'nrg_ti_gasm'
									  AND C.DimensionId = v.DimId
									  AND C.LabelEn = v.Label
							  ) <> 1
				) AS x;

			IF (@Unresolved IS NOT NULL)
				BEGIN
					SET @Msg = CONCAT(N'staging.usp_API_Eurostat_nrg_ti_gasm_Process: API_Log_Id ', @API_Log_Id,
									  N' has label(s) that do not resolve to exactly one code in Eurostat.arm.DimensionCode: ', @Unresolved,
									  N'. Nothing was written; the run after the DLP loader has seen the label succeeds.');
					THROW 51670, @Msg, 1;
				END

			-- DLP: Src resolves labels to codes and keeps one row per code key (the newest staged).
			;WITH Src AS (
				SELECT	R.RecordDate,
						R.API_Log_Id,
						R.freq,
						R.siec,
						R.partner,
						R.unit,
						R.geo,
						R.time_year,
						R.time_month,
						R.value,
						R.FreqCode,
						R.SiecCode,
						R.PartnerCode,
						R.UnitCode,
						R.GeoCode
					FROM (
						SELECT	S.RecordDate,
								S.API_Log_Id,
								S.freq,
								S.siec,
								S.partner,
								S.unit,
								S.geo,
								CAST(LEFT(S.time, 4) AS INT) AS time_year,
								CAST(RIGHT(S.time, 2) AS INT) AS time_month,
								S.value,
								Cf.Code AS FreqCode,
								Cs.Code AS SiecCode,
								Cp.Code AS PartnerCode,
								Cu.Code AS UnitCode,
								Cg.Code AS GeoCode,
								ROW_NUMBER() OVER (PARTITION BY LEFT(S.time, 4), RIGHT(S.time, 2), Cf.Code, Cs.Code, Cp.Code, Cu.Code, Cg.Code
												   ORDER BY S.Id DESC) AS RN
							FROM staging.API_Eurostat_nrg_ti_gasm AS S
								JOIN Eurostat.arm.DimensionCode AS Cf
									ON  Cf.DatasetCode = 'nrg_ti_gasm'
									AND Cf.DimensionId = 'freq'
									AND Cf.LabelEn = S.freq
								JOIN Eurostat.arm.DimensionCode AS Cs
									ON  Cs.DatasetCode = 'nrg_ti_gasm'
									AND Cs.DimensionId = 'siec'
									AND Cs.LabelEn = S.siec
								JOIN Eurostat.arm.DimensionCode AS Cp
									ON  Cp.DatasetCode = 'nrg_ti_gasm'
									AND Cp.DimensionId = 'partner'
									AND Cp.LabelEn = S.partner
								JOIN Eurostat.arm.DimensionCode AS Cu
									ON  Cu.DatasetCode = 'nrg_ti_gasm'
									AND Cu.DimensionId = 'unit'
									AND Cu.LabelEn = S.unit
								JOIN Eurostat.arm.DimensionCode AS Cg
									ON  Cg.DatasetCode = 'nrg_ti_gasm'
									AND Cg.DimensionId = 'geo'
									AND Cg.LabelEn = S.geo
							WHERE S.API_Log_Id = @API_Log_Id
					) AS R
					WHERE R.RN = 1
			)
			MERGE INTO ESTAT.nrg_ti_gasm D
			USING Src S ON	S.time_year = D.TimeYear AND
							S.time_month = D.TimeMonth AND
							S.FreqCode = D.FreqCode AND			-- DLP: the code key, every dimension
							S.SiecCode = D.SiecCode AND			-- DLP
							S.PartnerCode = D.PartnerCode AND	-- DLP
							S.UnitCode = D.UnitCode AND			-- DLP
							S.GeoCode = D.GeoCode				-- DLP
			WHEN NOT MATCHED THEN
				INSERT (RecordDate, API_Log_Id, TimeFrequency, SIEC, Partner, UnitOfMeasure, GeopiliticalEntity, TimeYear, TimeMonth, Value,
						FreqCode, SiecCode, PartnerCode, UnitCode, GeoCode, IsDLP)								-- DLP
				VALUES (S.RecordDate, S.API_Log_Id, S.freq, S.siec, S.partner, S.unit, S.geo, S.time_year, S.time_month, S.value,
						S.FreqCode, S.SiecCode, S.PartnerCode, S.UnitCode, S.GeoCode, 0)						-- DLP
			WHEN MATCHED AND (D.Value IS NULL OR S.value <> D.Value										-- DLP: NULL-safe; labels too
							  OR ISNULL(D.TimeFrequency, N'') <> S.freq COLLATE Latin1_General_BIN2
							  OR ISNULL(D.SIEC, N'') <> S.siec COLLATE Latin1_General_BIN2
							  OR ISNULL(D.Partner, N'') <> S.partner COLLATE Latin1_General_BIN2
							  OR ISNULL(D.UnitOfMeasure, N'') <> S.unit COLLATE Latin1_General_BIN2
							  OR ISNULL(D.GeopiliticalEntity, N'') <> S.geo COLLATE Latin1_General_BIN2) THEN
				UPDATE SET	Value = S.Value,
							TimeFrequency = S.freq,				-- DLP
							SIEC = S.siec,						-- DLP
							Partner = S.partner,				-- DLP
							UnitOfMeasure = S.unit,				-- DLP
							GeopiliticalEntity = S.geo,			-- DLP
							RecordDate = S.RecordDate,
							API_Log_Id = S.API_Log_Id,
							update_timestamp = GETDATE(),		-- DLP
							IsDLP = 0;							-- DLP


			UPDATE vendor.API_Info_Log
				SET IsProcessed = 1
				WHERE Id = @API_Log_Id

		END

	-- Clean up. Delete "Raw" data that iss over a month old
	DELETE R
		FROM staging.API_Eurostat_nrg_ti_gasm R
				JOIN vendor.API_Info_Log A ON R.API_Log_Id = A.Id
		WHERE (A.IsProcessed = 1 AND R.RecordDate < DATEADD(WEEK, -1, GETDATE())) OR R.RecordDate < DATEADD(MONTH, -1, GETDATE())

END
GO

-- -------------------------------------------------------------------------------------
-- Part 5c. P8 patch of staging.usp_API_Eurostat_nrg_te_gasm_Process (original layout; "DLP"
-- marks changes).
-- -------------------------------------------------------------------------------------
CREATE OR ALTER PROCEDURE staging.usp_API_Eurostat_nrg_te_gasm_Process
AS
BEGIN

	--RETURN;

	SET NOCOUNT ON;
	SET XACT_ABORT ON;

	DECLARE @API_Log_Id INT = 0,
			@API_Id INT = 41

	-- DLP 2026-12-16 (Eurostat H1, design §9.5 P8): keyed on CODES (UX_nrg_te_gasm_NaturalKey);
	-- labels resolve through Eurostat.arm.DimensionCode; an unresolvable label fails the run (51670).
	DECLARE @Unresolved NVARCHAR(1000),		-- DLP
			@Msg NVARCHAR(2048)				-- DLP

	WHILE EXISTS (SELECT TOP (1) 1 FROM vendor.API_Info_Log WHERE API_Id = @API_Id AND IsComplete = 1 AND IsProcessed = 0 AND Id > @API_Log_Id)
		BEGIN
			SELECT TOP (1) @API_Log_Id = Id
				FROM vendor.API_Info_Log
				WHERE API_Id = @API_Id AND IsComplete = 1 AND IsProcessed = 0 AND Id > @API_Log_Id
				ORDER BY Id ASC

			-- DLP: every staged label must resolve to exactly one code.
			SET @Unresolved = NULL;

			SELECT @Unresolved = STRING_AGG(CONCAT(x.Col, N'=', x.Label), N'; ')
				FROM (
					SELECT DISTINCT TOP (10) v.Col, v.Label
						FROM staging.API_Eurostat_nrg_te_gasm AS S
							CROSS APPLY (
								VALUES (N'freq', 'freq', S.freq),
									   (N'siec', 'siec', S.siec),
									   (N'partner', 'partner', S.partner),
									   (N'unit', 'unit', S.unit),
									   (N'geo', 'geo', S.geo)
							) AS v (Col, DimId, Label)
						WHERE S.API_Log_Id = @API_Log_Id
						  AND (
								SELECT COUNT(*)
									FROM Eurostat.arm.DimensionCode AS C
									WHERE C.DatasetCode = 'nrg_te_gasm'
									  AND C.DimensionId = v.DimId
									  AND C.LabelEn = v.Label
							  ) <> 1
				) AS x;

			IF (@Unresolved IS NOT NULL)
				BEGIN
					SET @Msg = CONCAT(N'staging.usp_API_Eurostat_nrg_te_gasm_Process: API_Log_Id ', @API_Log_Id,
									  N' has label(s) that do not resolve to exactly one code in Eurostat.arm.DimensionCode: ', @Unresolved,
									  N'. Nothing was written; the run after the DLP loader has seen the label succeeds.');
					THROW 51670, @Msg, 1;
				END

			-- DLP: Src resolves labels to codes and keeps one row per code key (the newest staged).
			;WITH Src AS (
				SELECT	R.RecordDate,
						R.API_Log_Id,
						R.freq,
						R.siec,
						R.partner,
						R.unit,
						R.geo,
						R.time_year,
						R.time_month,
						R.value,
						R.FreqCode,
						R.SiecCode,
						R.PartnerCode,
						R.UnitCode,
						R.GeoCode
					FROM (
						SELECT	S.RecordDate,
								S.API_Log_Id,
								S.freq,
								S.siec,
								S.partner,
								S.unit,
								S.geo,
								CAST(LEFT(S.time, 4) AS INT) AS time_year,
								CAST(RIGHT(S.time, 2) AS INT) AS time_month,
								S.value,
								Cf.Code AS FreqCode,
								Cs.Code AS SiecCode,
								Cp.Code AS PartnerCode,
								Cu.Code AS UnitCode,
								Cg.Code AS GeoCode,
								ROW_NUMBER() OVER (PARTITION BY LEFT(S.time, 4), RIGHT(S.time, 2), Cf.Code, Cs.Code, Cp.Code, Cu.Code, Cg.Code
												   ORDER BY S.Id DESC) AS RN
							FROM staging.API_Eurostat_nrg_te_gasm AS S
								JOIN Eurostat.arm.DimensionCode AS Cf
									ON  Cf.DatasetCode = 'nrg_te_gasm'
									AND Cf.DimensionId = 'freq'
									AND Cf.LabelEn = S.freq
								JOIN Eurostat.arm.DimensionCode AS Cs
									ON  Cs.DatasetCode = 'nrg_te_gasm'
									AND Cs.DimensionId = 'siec'
									AND Cs.LabelEn = S.siec
								JOIN Eurostat.arm.DimensionCode AS Cp
									ON  Cp.DatasetCode = 'nrg_te_gasm'
									AND Cp.DimensionId = 'partner'
									AND Cp.LabelEn = S.partner
								JOIN Eurostat.arm.DimensionCode AS Cu
									ON  Cu.DatasetCode = 'nrg_te_gasm'
									AND Cu.DimensionId = 'unit'
									AND Cu.LabelEn = S.unit
								JOIN Eurostat.arm.DimensionCode AS Cg
									ON  Cg.DatasetCode = 'nrg_te_gasm'
									AND Cg.DimensionId = 'geo'
									AND Cg.LabelEn = S.geo
							WHERE S.API_Log_Id = @API_Log_Id
					) AS R
					WHERE R.RN = 1
			)
			MERGE INTO ESTAT.nrg_te_gasm D
			USING Src S ON	S.time_year = D.TimeYear AND
							S.time_month = D.TimeMonth AND
							S.FreqCode = D.FreqCode AND			-- DLP: the code key, every dimension
							S.SiecCode = D.SiecCode AND			-- DLP
							S.PartnerCode = D.PartnerCode AND	-- DLP
							S.UnitCode = D.UnitCode AND			-- DLP
							S.GeoCode = D.GeoCode				-- DLP
			WHEN NOT MATCHED THEN
				INSERT (RecordDate, API_Log_Id, TimeFrequency, Partner, SIEC, UnitOfMeasure, GeopiliticalEntity, TimeYear, TimeMonth, Value,
						FreqCode, SiecCode, PartnerCode, UnitCode, GeoCode, IsDLP)								-- DLP
				VALUES (S.RecordDate, S.API_Log_Id, S.freq, S.partner, S.siec, S.unit, S.geo, S.time_year, S.time_month, S.Value,
						S.FreqCode, S.SiecCode, S.PartnerCode, S.UnitCode, S.GeoCode, 0)						-- DLP
			WHEN MATCHED AND (D.Value IS NULL OR S.value <> D.Value										-- DLP: NULL-safe; labels too
							  OR ISNULL(D.TimeFrequency, N'') <> S.freq COLLATE Latin1_General_BIN2
							  OR ISNULL(D.SIEC, N'') <> S.siec COLLATE Latin1_General_BIN2
							  OR ISNULL(D.Partner, N'') <> S.partner COLLATE Latin1_General_BIN2
							  OR ISNULL(D.UnitOfMeasure, N'') <> S.unit COLLATE Latin1_General_BIN2
							  OR ISNULL(D.GeopiliticalEntity, N'') <> S.geo COLLATE Latin1_General_BIN2) THEN
				UPDATE SET	Value = S.Value,
							TimeFrequency = S.freq,				-- DLP
							SIEC = S.siec,						-- DLP
							Partner = S.partner,				-- DLP
							UnitOfMeasure = S.unit,				-- DLP
							GeopiliticalEntity = S.geo,			-- DLP
							API_Log_Id = S.API_Log_Id,
							RecordDate = S.RecordDate,
							update_timestamp = GETDATE(),		-- DLP
							IsDLP = 0;							-- DLP


			UPDATE vendor.API_Info_Log
				SET IsProcessed = 1
				WHERE Id = @API_Log_Id

		END

	-- Clean up. Delete "Raw" data that iss over a month old
	DELETE R
		FROM staging.API_Eurostat_nrg_te_gasm R
				JOIN vendor.API_Info_Log A ON R.API_Log_Id = A.Id
		WHERE (A.IsProcessed = 1 AND R.RecordDate < DATEADD(WEEK, -1, GETDATE())) OR R.RecordDate < DATEADD(MONTH, -1, GETDATE())

END
GO

-- -------------------------------------------------------------------------------------
-- Part 5d. P8 patch of staging.usp_API_Eurostat_nrg_cb_pem_Process (original layout; "DLP"
-- marks changes).
-- -------------------------------------------------------------------------------------
CREATE OR ALTER PROCEDURE [staging].[usp_API_Eurostat_nrg_cb_pem_Process]
AS
BEGIN

	--RETURN;

	SET NOCOUNT ON;
	SET XACT_ABORT ON;

	DECLARE @API_Log_Id INT = 0,
			@API_Id INT = 40

	-- DLP 2026-12-16 (Eurostat H1, design §9.5 P8): keyed on CODES (UX_nrg_cb_pem_NaturalKey);
	-- labels resolve through Eurostat.arm.DimensionCode; an unresolvable label fails the run (51670).
	DECLARE @Unresolved NVARCHAR(1000),		-- DLP
			@Msg NVARCHAR(2048)				-- DLP

	WHILE EXISTS (SELECT TOP (1) 1 FROM vendor.API_Info_Log WHERE API_Id = @API_Id AND IsComplete = 1 AND IsProcessed = 0 AND Id > @API_Log_Id)
		BEGIN
			SELECT TOP (1) @API_Log_Id = Id
				FROM vendor.API_Info_Log
				WHERE API_Id = @API_Id AND IsComplete = 1 AND IsProcessed = 0 AND Id > @API_Log_Id
				ORDER BY Id ASC

			-- DLP: every staged label must resolve to exactly one code.
			SET @Unresolved = NULL;

			SELECT @Unresolved = STRING_AGG(CONCAT(x.Col, N'=', x.Label), N'; ')
				FROM (
					SELECT DISTINCT TOP (10) v.Col, v.Label
						FROM staging.API_Eurostat_nrg_cb_pem AS S
							CROSS APPLY (
								VALUES (N'freq', 'freq', S.freq),
									   (N'siec', 'siec', S.siec),
									   (N'unit', 'unit', S.unit),
									   (N'geo', 'geo', S.geo)
							) AS v (Col, DimId, Label)
						WHERE S.API_Log_Id = @API_Log_Id
						  AND (
								SELECT COUNT(*)
									FROM Eurostat.arm.DimensionCode AS C
									WHERE C.DatasetCode = 'nrg_cb_pem'
									  AND C.DimensionId = v.DimId
									  AND C.LabelEn = v.Label
							  ) <> 1
				) AS x;

			IF (@Unresolved IS NOT NULL)
				BEGIN
					SET @Msg = CONCAT(N'staging.usp_API_Eurostat_nrg_cb_pem_Process: API_Log_Id ', @API_Log_Id,
									  N' has label(s) that do not resolve to exactly one code in Eurostat.arm.DimensionCode: ', @Unresolved,
									  N'. Nothing was written; the run after the DLP loader has seen the label succeeds.');
					THROW 51670, @Msg, 1;
				END

			-- DLP: Src resolves labels to codes and keeps one row per code key (the newest staged).
			;WITH Src AS (
				SELECT	R.RecordDate,
						R.API_Log_Id,
						R.freq,
						R.siec,
						R.unit,
						R.geo,
						R.time_year,
						R.time_month,
						R.value,
						R.FreqCode,
						R.SiecCode,
						R.UnitCode,
						R.GeoCode
					FROM (
						SELECT	S.RecordDate,
								S.API_Log_Id,
								S.freq,
								S.siec,
								S.unit,
								S.geo,
								CAST(LEFT(S.time, 4) AS INT) AS time_year,
								CAST(RIGHT(S.time, 2) AS INT) AS time_month,
								S.value,
								Cf.Code AS FreqCode,
								Cs.Code AS SiecCode,
								Cu.Code AS UnitCode,
								Cg.Code AS GeoCode,
								ROW_NUMBER() OVER (PARTITION BY LEFT(S.time, 4), RIGHT(S.time, 2), Cf.Code, Cs.Code, Cu.Code, Cg.Code
												   ORDER BY S.Id DESC) AS RN
							FROM staging.API_Eurostat_nrg_cb_pem AS S
								JOIN Eurostat.arm.DimensionCode AS Cf
									ON  Cf.DatasetCode = 'nrg_cb_pem'
									AND Cf.DimensionId = 'freq'
									AND Cf.LabelEn = S.freq
								JOIN Eurostat.arm.DimensionCode AS Cs
									ON  Cs.DatasetCode = 'nrg_cb_pem'
									AND Cs.DimensionId = 'siec'
									AND Cs.LabelEn = S.siec
								JOIN Eurostat.arm.DimensionCode AS Cu
									ON  Cu.DatasetCode = 'nrg_cb_pem'
									AND Cu.DimensionId = 'unit'
									AND Cu.LabelEn = S.unit
								JOIN Eurostat.arm.DimensionCode AS Cg
									ON  Cg.DatasetCode = 'nrg_cb_pem'
									AND Cg.DimensionId = 'geo'
									AND Cg.LabelEn = S.geo
							WHERE S.API_Log_Id = @API_Log_Id
					) AS R
					WHERE R.RN = 1
			)
			MERGE INTO ESTAT.nrg_cb_pem D
			USING Src S ON	S.time_year = D.TimeYear AND
							S.time_month = D.TimeMonth AND
							S.FreqCode = D.FreqCode AND			-- DLP: the code key, every dimension
							S.SiecCode = D.SiecCode AND			-- DLP
							S.UnitCode = D.UnitCode AND			-- DLP
							S.GeoCode = D.GeoCode				-- DLP
			WHEN NOT MATCHED THEN
				INSERT (RecordDate, API_Log_Id, TimeFrequency, SIEC, UnitOfMeasure, GeopiliticalEntity, TimeYear, TimeMonth, Value,
						FreqCode, SiecCode, UnitCode, GeoCode, IsDLP)											-- DLP
				VALUES (S.RecordDate, S.API_Log_Id, S.freq, S.siec, S.unit, S.geo, S.time_year, S.time_month, S.Value,
						S.FreqCode, S.SiecCode, S.UnitCode, S.GeoCode, 0)										-- DLP
			WHEN MATCHED AND (D.Value IS NULL OR S.value <> D.Value										-- DLP: NULL-safe; labels too
							  OR ISNULL(D.TimeFrequency, N'') <> S.freq COLLATE Latin1_General_BIN2
							  OR ISNULL(D.SIEC, N'') <> S.siec COLLATE Latin1_General_BIN2
							  OR ISNULL(D.UnitOfMeasure, N'') <> S.unit COLLATE Latin1_General_BIN2
							  OR ISNULL(D.GeopiliticalEntity, N'') <> S.geo COLLATE Latin1_General_BIN2) THEN
				UPDATE SET	Value = S.Value,
							TimeFrequency = S.freq,				-- DLP
							SIEC = S.siec,						-- DLP
							UnitOfMeasure = S.unit,				-- DLP
							GeopiliticalEntity = S.geo,			-- DLP
							API_Log_Id = S.API_Log_Id,
							RecordDate = S.RecordDate,
							update_timestamp = GETDATE(),		-- DLP
							IsDLP = 0;							-- DLP


			UPDATE vendor.API_Info_Log
				SET IsProcessed = 1
				WHERE Id = @API_Log_Id

		END

	-- Clean up. Delete "Raw" data that iss over a month old
	DELETE R
		FROM staging.API_Eurostat_nrg_cb_pem R
				JOIN vendor.API_Info_Log A ON R.API_Log_Id = A.Id
		WHERE (A.IsProcessed = 1 AND R.RecordDate < DATEADD(WEEK, -1, GETDATE())) OR R.RecordDate < DATEADD(MONTH, -1, GETDATE())

END
GO

-- -------------------------------------------------------------------------------------
-- Part 6. Refresh the four views' metadata (their text changes only in H4) and report.
-- -------------------------------------------------------------------------------------
SET NOCOUNT ON;

IF (OBJECT_ID(N'ESTAT.v_nrg_cb_gasm', N'V') IS NOT NULL)
    BEGIN
        EXEC sp_refreshview N'ESTAT.v_nrg_cb_gasm';
    END

IF (OBJECT_ID(N'ESTAT.v_nrg_ti_gasm', N'V') IS NOT NULL)
    BEGIN
        EXEC sp_refreshview N'ESTAT.v_nrg_ti_gasm';
    END

IF (OBJECT_ID(N'ESTAT.v_nrg_te_gasm', N'V') IS NOT NULL)
    BEGIN
        EXEC sp_refreshview N'ESTAT.v_nrg_te_gasm';
    END

IF (OBJECT_ID(N'ESTAT.v_nrg_cb_pem', N'V') IS NOT NULL)
    BEGIN
        EXEC sp_refreshview N'ESTAT.v_nrg_cb_pem';
    END

SELECT OBJECT_SCHEMA_NAME(ps.object_id) + N'.' + OBJECT_NAME(ps.object_id) AS TableName,
       SUM(ps.row_count) AS RowsNow
    FROM sys.dm_db_partition_stats AS ps
    WHERE ps.index_id IN (0, 1)
      AND ps.object_id IN (OBJECT_ID(N'ESTAT.nrg_cb_gasm'), OBJECT_ID(N'ESTAT.nrg_ti_gasm'), OBJECT_ID(N'ESTAT.nrg_te_gasm'),
                           OBJECT_ID(N'ESTAT.nrg_cb_pem'), OBJECT_ID(N'ESTAT.nrg_cb_gasm_Removed'), OBJECT_ID(N'ESTAT.nrg_ti_gasm_Removed'),
                           OBJECT_ID(N'ESTAT.nrg_te_gasm_Removed'), OBJECT_ID(N'ESTAT.nrg_cb_pem_Removed'))
    GROUP BY ps.object_id
    ORDER BY TableName;

SELECT OBJECT_NAME(i.object_id) AS TableName, i.name AS IndexName, i.is_unique
    FROM sys.indexes AS i
    WHERE i.object_id IN (OBJECT_ID(N'ESTAT.nrg_cb_gasm'), OBJECT_ID(N'ESTAT.nrg_ti_gasm'),
                          OBJECT_ID(N'ESTAT.nrg_te_gasm'), OBJECT_ID(N'ESTAT.nrg_cb_pem'))
    ORDER BY TableName, i.index_id;
GO

SET NOEXEC OFF;
GO

DROP TABLE IF EXISTS #EurostatH1Approved;
DROP TABLE IF EXISTS #EurostatH1Map;
DROP TABLE IF EXISTS #EurostatH1Unresolved;
GO
