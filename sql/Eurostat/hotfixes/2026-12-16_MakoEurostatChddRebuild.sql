USE [Mako];
GO

-- =====================================================================================
-- Eurostat H2 - Mako: rebuild ESTAT.nrg_chdd_m from arm and swap it in by name
-- (design §9.5 H2, E3, P7, P8; facts §13a)
--
-- WHERE IT RUNS    ARMH-OPSDB01 / Mako (reads Eurostat.arm read-only). 🔒 PROD write: owner
--                  only. Outside 06:00-07:00 Central (the legacy run). Minutes; the swap
--                  itself holds a schema lock for seconds.
-- ORDER (§10)      Step 6, after H1. Then H3 (the merge proc), then H4 (the views).
--
-- WHY  The legacy MERGE compares year with month (D1), so the table holds every daily vintage:
--   17,146,224 rows for ~34k keys. Deleting ~17.1M rows in place would log the table's size and
--   lock a table read daily, so it is rebuilt from arm instead and swapped by name (E3).
--
-- WHAT IT CHANGES
--   Part 0  Read-only pre-checks (nothing changes unless all pass): the legacy table has the
--           §13a columns in order and no index, trigger, check or foreign key beyond its PK;
--           ESTAT.v_nrg_chdd_m has its 2026-12-16 shape; no legacy Eurostat proc is executing;
--           Eurostat.arm.nrg_chdd_m holds the loaded release (live rows = ObsCount +
--           StatusOnlyCount) and every live code has a label. Takes the build applock.
--   Part 1  ESTAT.nrg_chdd_m_DLP: the legacy columns in their order and types (API_Log_Id,
--           Value and the labels nullable), + FreqCode, UnitCode, IndicNrgCode, GeoCode
--           VARCHAR(20) NOT NULL, ObsFlag, ConfStatus, dlp_last_update DATETIME2(3),
--           update_timestamp DATETIME DEFAULT GETDATE(), IsDLP BIT DEFAULT 0 (the same shape
--           H1 gives the other four tables). Id IDENTITY seeded ABOVE the legacy MAX(Id) /
--           IDENT_CURRENT, rounded up to the next million plus one million, so no new Id can
--           collide with one a reader has seen. Clustered PK (TimeYear, TimeMonth, Id);
--           UX_nrg_chdd_m_NaturalKey UNIQUE (TimeYear, TimeMonth, FreqCode, UnitCode,
--           IndicNrgCode, GeoCode); IX_nrg_chdd_m_dlp_last_update. Any DEFAULT constraint
--           the legacy table carries is copied (as <name>_DLP).
--           Filled from arm's LIVE rows: labels = arm's current EN labels (§9.1),
--           dlp_last_update = ModifiedAtUtc, IsDLP = 1, so the merge continues from that
--           watermark. Re-running before the swap rebuilds _DLP (this script's own artefact,
--           which nothing reads).
--   Part 2  ONE transaction (LOCK_TIMEOUT 60 s; on timeout everything rolls back - re-run):
--           ESTAT.nrg_chdd_m -> nrg_chdd_m_Legacy (PK -> PK_ESTAT_nrg_chdd_m_Legacy);
--           nrg_chdd_m_DLP -> nrg_chdd_m (PK -> PK_ESTAT_nrg_chdd_m); every explicit
--           permission the table carried is re-issued (§13a: none exist today, so normally
--           none); sp_refreshview on every view that read it; then it VERIFIES the grants and
--           that ESTAT.v_nrg_chdd_m still returns its 8 columns with the same names, order and
--           types - else it rolls everything back.
--   Part 3  Gate: the proc below is patched only once the swap is in place.
--   Part 4  P8: staging.usp_API_Eurostat_nrg_chdd_m_Process resolves labels to codes and
--           MERGEs ON (TimeYear, TimeMonth, codes) - which also fixes D1 for a rollback.
--   ESTAT.nrg_chdd_m_Legacy (all 519 vintages, 1979 included) stays as the archive until
--   DropLegacy (decision B).
-- RE-RUNNABLE      After a successful swap, Parts 1-2 are skipped and Part 4 is re-applied.
-- REVERT
--   Proc: 2026-12-16_MakoEurostatChddRebuild_Revert.sql (verbatim 2026-12-16 capture) - only
--   after the swap is undone by hand. The swap is not reverted by design (§9.7); if it ever
--   must be: in one transaction rename nrg_chdd_m -> nrg_chdd_m_DLP and nrg_chdd_m_Legacy ->
--   nrg_chdd_m (and their PKs back), then sp_refreshview N'ESTAT.v_nrg_chdd_m'.
-- =====================================================================================

SET NOCOUNT ON;
GO

-- -------------------------------------------------------------------------------------
-- Part 0. Pre-checks - READ-ONLY - and the build applock (session-owned).
-- -------------------------------------------------------------------------------------
DECLARE @Problems NVARCHAR(4000) = N'',
        @Bad      NVARCHAR(MAX),
        @Lock     INT,
        @n        BIGINT,
        @Expected BIGINT,
        @NoLabel  BIGINT;

IF (OBJECT_ID(N'ESTAT.nrg_chdd_m_Legacy', N'U') IS NOT NULL)
    BEGIN
        IF (COL_LENGTH(N'ESTAT.nrg_chdd_m', N'FreqCode') IS NOT NULL)
            BEGIN
                PRINT N'H2: the swap has already been done; only the legacy proc patch (Part 4) is re-applied.';
            END
        ELSE
            BEGIN
                SET @Problems += N' ESTAT.nrg_chdd_m_Legacy exists but ESTAT.nrg_chdd_m is not the rebuilt table; inspect by hand.';
            END
    END
ELSE
    BEGIN
        IF (OBJECT_ID(N'ESTAT.nrg_chdd_m', N'U') IS NULL
            OR OBJECT_ID(N'ESTAT.v_nrg_chdd_m', N'V') IS NULL
            OR OBJECT_ID(N'staging.usp_API_Eurostat_nrg_chdd_m_Process', N'P') IS NULL)
            BEGIN
                SET @Problems += N' ESTAT.nrg_chdd_m, ESTAT.v_nrg_chdd_m or staging.usp_API_Eurostat_nrg_chdd_m_Process is missing.';
            END

        -- The legacy columns, in order (§13a).
        DECLARE @Expect TABLE (Ord INT NOT NULL PRIMARY KEY, ColumnName SYSNAME NOT NULL, TypeName SYSNAME NOT NULL, MaxLength SMALLINT NOT NULL);

        INSERT INTO @Expect (Ord, ColumnName, TypeName, MaxLength)
            VALUES ( 1, N'Id',                 N'int',      4),
                   ( 2, N'RecordDate',         N'datetime', 8),
                   ( 3, N'API_Log_Id',         N'int',      4),
                   ( 4, N'TimeFrequency',      N'nvarchar', 300),
                   ( 5, N'UnitOfMeasure',      N'nvarchar', 300),
                   ( 6, N'EnergyIndicator',    N'nvarchar', 300),
                   ( 7, N'GeopiliticalEntity', N'nvarchar', 300),
                   ( 8, N'TimeYear',           N'int',      4),
                   ( 9, N'TimeMonth',          N'int',      4),
                   (10, N'Value',              N'float',    8);

        SELECT @Bad = STRING_AGG(CAST(CONCAT(N'#', ISNULL(e.Ord, a.Ord), N' ', ISNULL(e.ColumnName, a.name)) AS NVARCHAR(MAX)), N', ')
            FROM @Expect AS e
                FULL JOIN (
                    SELECT ROW_NUMBER() OVER (ORDER BY c.column_id) AS Ord,
                           c.name,
                           TYPE_NAME(c.user_type_id) AS TypeName,
                           c.max_length
                        FROM sys.columns AS c
                        WHERE c.object_id = OBJECT_ID(N'ESTAT.nrg_chdd_m')
                ) AS a
                    ON a.Ord = e.Ord
            WHERE e.Ord IS NULL
               OR a.Ord IS NULL
               OR a.name <> e.ColumnName
               OR a.TypeName <> e.TypeName
               OR a.max_length <> e.MaxLength;

        IF (@Bad IS NOT NULL)
            BEGIN
                SET @Problems += CONCAT(N' ESTAT.nrg_chdd_m columns differ from the 2026-12-16 catalog (name/order/type): ', LEFT(@Bad, 600), N'.');
            END

        IF (ISNULL(COLUMNPROPERTY(OBJECT_ID(N'ESTAT.nrg_chdd_m'), N'Id', 'IsIdentity'), 0) <> 1)
            BEGIN
                SET @Problems += N' ESTAT.nrg_chdd_m.Id is not an IDENTITY.';
            END

        IF (OBJECT_ID(N'ESTAT.PK_ESTAT_nrg_chdd_m', N'PK') IS NULL)
            BEGIN
                SET @Problems += N' ESTAT.nrg_chdd_m has no PK named PK_ESTAT_nrg_chdd_m.';
            END

        IF (EXISTS (
                SELECT 1
                    FROM sys.indexes AS i
                    WHERE i.object_id = OBJECT_ID(N'ESTAT.nrg_chdd_m')
                      AND i.index_id > 1
            )
            OR EXISTS (
                SELECT 1
                    FROM sys.triggers AS tr
                    WHERE tr.parent_id = OBJECT_ID(N'ESTAT.nrg_chdd_m')
            )
            OR EXISTS (
                SELECT 1
                    FROM sys.check_constraints AS cc
                    WHERE cc.parent_object_id = OBJECT_ID(N'ESTAT.nrg_chdd_m')
            )
            OR EXISTS (
                SELECT 1
                    FROM sys.foreign_keys AS fk
                    WHERE fk.parent_object_id = OBJECT_ID(N'ESTAT.nrg_chdd_m')
                       OR fk.referenced_object_id = OBJECT_ID(N'ESTAT.nrg_chdd_m')
            ))
            BEGIN
                SET @Problems += N' ESTAT.nrg_chdd_m carries an index, trigger, check or foreign key beyond its PK (§13a found none); this script would not carry it over.';
            END

        IF (EXISTS (
                SELECT 1
                    FROM sys.sql_expression_dependencies AS d
                    WHERE d.is_schema_bound_reference = 1
                      AND d.referenced_id = OBJECT_ID(N'ESTAT.nrg_chdd_m')
            ))
            BEGIN
                SET @Problems += N' A schema-bound object references ESTAT.nrg_chdd_m; the rename would fail.';
            END

        IF (OBJECT_ID(N'ESTAT.PK_ESTAT_nrg_chdd_m_Legacy') IS NOT NULL
            OR OBJECT_ID(N'ESTAT.DF_ESTAT_nrg_chdd_m_update_timestamp') IS NOT NULL
            OR OBJECT_ID(N'ESTAT.DF_ESTAT_nrg_chdd_m_IsDLP') IS NOT NULL)
            BEGIN
                -- (they may belong to a leftover ESTAT.nrg_chdd_m_DLP, which Part 1 drops)
                IF (OBJECT_ID(N'ESTAT.nrg_chdd_m_DLP', N'U') IS NULL)
                    BEGIN
                        SET @Problems += N' A constraint name this script creates already exists (PK_ESTAT_nrg_chdd_m_Legacy / DF_ESTAT_nrg_chdd_m_*).';
                    END
            END

        -- The view still has its 2026-12-16 shape (re-checked after the swap).
        DECLARE @ViewShape TABLE (Ord INT NOT NULL PRIMARY KEY, ColumnName SYSNAME NOT NULL, TypeName SYSNAME NOT NULL, MaxLength SMALLINT NOT NULL);

        INSERT INTO @ViewShape (Ord, ColumnName, TypeName, MaxLength)
            VALUES (1, N'Id',                 N'int',      4),
                   (2, N'TimeFrequency',      N'nvarchar', 300),
                   (3, N'UnitOfMeasure',      N'nvarchar', 300),
                   (4, N'EnergyIndicator',    N'nvarchar', 300),
                   (5, N'GeopiliticalEntity', N'nvarchar', 300),
                   (6, N'TimeYear',           N'int',      4),
                   (7, N'TimeMonth',          N'int',      4),
                   (8, N'Value',              N'float',    8);

        SET @Bad = NULL;

        SELECT @Bad = STRING_AGG(CAST(CONCAT(N'#', ISNULL(e.Ord, a.column_id), N' ', ISNULL(e.ColumnName, a.name)) AS NVARCHAR(MAX)), N', ')
            FROM @ViewShape AS e
                FULL JOIN (
                    SELECT c.column_id, c.name, TYPE_NAME(c.user_type_id) AS TypeName, c.max_length
                        FROM sys.columns AS c
                        WHERE c.object_id = OBJECT_ID(N'ESTAT.v_nrg_chdd_m')
                ) AS a
                    ON a.column_id = e.Ord
            WHERE e.Ord IS NULL
               OR a.column_id IS NULL
               OR a.name <> e.ColumnName
               OR a.TypeName <> e.TypeName
               OR a.max_length <> e.MaxLength;

        IF (@Bad IS NOT NULL)
            BEGIN
                SET @Problems += CONCAT(N' ESTAT.v_nrg_chdd_m differs from its 2026-12-16 shape: ', LEFT(@Bad, 400), N'.');
            END

        IF (EXISTS (
                SELECT 1
                    FROM sys.dm_exec_requests AS r
                        CROSS APPLY sys.dm_exec_sql_text(r.sql_handle) AS q
                    WHERE r.session_id <> @@SPID
                      AND q.dbid = DB_ID()
                      AND q.objectid = OBJECT_ID(N'staging.usp_API_Eurostat_nrg_chdd_m_Process')
            ))
            BEGIN
                SET @Problems += N' staging.usp_API_Eurostat_nrg_chdd_m_Process is executing right now; wait for the legacy run to finish.';
            END

        -- Eurostat: the loaded release is complete and labelled.
        IF (DB_ID(N'Eurostat') IS NULL
            OR OBJECT_ID(N'Eurostat.arm.nrg_chdd_m', N'U') IS NULL
            OR OBJECT_ID(N'Eurostat.arm.DimensionCode', N'U') IS NULL
            OR OBJECT_ID(N'Eurostat.arm.Dataset', N'U') IS NULL)
            BEGIN
                SET @Problems += N' Database Eurostat or arm.nrg_chdd_m / arm.DimensionCode / arm.Dataset is missing.';
            END
        ELSE
            BEGIN
                EXEC sp_executesql
                    N'SELECT @live = COUNT_BIG(*)
                          FROM Eurostat.arm.nrg_chdd_m AS a
                          WHERE a.IsDeleted = 0;

                      SELECT @expected = d.ObsCount + d.StatusOnlyCount
                          FROM Eurostat.arm.Dataset AS d
                          WHERE d.DatasetCode = ''nrg_chdd_m'';

                      SELECT @nolabel = COUNT_BIG(*)
                          FROM Eurostat.arm.nrg_chdd_m AS a
                              LEFT JOIN Eurostat.arm.DimensionCode AS l1
                                  ON  l1.DatasetCode = ''nrg_chdd_m''
                                  AND l1.DimensionId = ''freq''
                                  AND l1.Code = a.Freq
                              LEFT JOIN Eurostat.arm.DimensionCode AS l2
                                  ON  l2.DatasetCode = ''nrg_chdd_m''
                                  AND l2.DimensionId = ''unit''
                                  AND l2.Code = a.Unit
                              LEFT JOIN Eurostat.arm.DimensionCode AS l3
                                  ON  l3.DatasetCode = ''nrg_chdd_m''
                                  AND l3.DimensionId = ''indic_nrg''
                                  AND l3.Code = a.IndicNrg
                              LEFT JOIN Eurostat.arm.DimensionCode AS l4
                                  ON  l4.DatasetCode = ''nrg_chdd_m''
                                  AND l4.DimensionId = ''geo''
                                  AND l4.Code = a.Geo
                          WHERE a.IsDeleted = 0
                            AND (l1.LabelEn IS NULL OR l2.LabelEn IS NULL OR l3.LabelEn IS NULL OR l4.LabelEn IS NULL);',
                    N'@live BIGINT OUTPUT, @expected BIGINT OUTPUT, @nolabel BIGINT OUTPUT',
                    @live = @n OUTPUT, @expected = @Expected OUTPUT, @nolabel = @NoLabel OUTPUT;

                IF (ISNULL(@n, 0) = 0)
                    BEGIN
                        SET @Problems += N' Eurostat.arm.nrg_chdd_m holds no live rows (the loader has not loaded it).';
                    END
                ELSE IF (@Expected IS NULL OR @n <> @Expected)
                    BEGIN
                        SET @Problems += CONCAT(N' Eurostat.arm.nrg_chdd_m has ', @n, N' live rows but arm.Dataset expects ', ISNULL(CONVERT(NVARCHAR(20), @Expected), N'(no row)'), N'.');
                    END

                IF (@NoLabel > 0)
                    BEGIN
                        SET @Problems += CONCAT(N' ', @NoLabel, N' live arm.nrg_chdd_m row(s) carry a code with no label.');
                    END
            END
    END

IF (@Problems = N'')
    BEGIN
        EXEC @Lock = sp_getapplock @Resource = N'Mako.ESTAT.nrg_chdd_m.Rebuild', @LockMode = 'Exclusive',
                                   @LockOwner = 'Session', @LockTimeout = 0;

        IF (@Lock < 0)
            BEGIN
                SET @Problems += N' Another session holds the rebuild lock (H2 is already running).';
            END
    END

IF (@Problems <> N'')
    BEGIN
        RAISERROR(N'H2 refused, nothing changed:%s', 16, 1, @Problems);
        SET NOEXEC ON;
    END
ELSE
    BEGIN
        PRINT N'H2: pre-checks passed.';
    END
GO

-- -------------------------------------------------------------------------------------
-- Part 1a. Create ESTAT.nrg_chdd_m_DLP (dynamic: the IDENTITY seed is computed).
-- -------------------------------------------------------------------------------------
SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @Base BIGINT,
        @Cur  BIGINT,
        @Seed BIGINT,
        @sql  NVARCHAR(MAX),
        @Msg  NVARCHAR(2048);

BEGIN TRY
    IF (OBJECT_ID(N'ESTAT.nrg_chdd_m_Legacy', N'U') IS NOT NULL)
        BEGIN
            PRINT N'H2 part 1a: the swap has already been done; nothing to build.';
        END
    ELSE
        BEGIN
            -- This script's own build artefact: nothing reads it before the swap.
            DROP TABLE IF EXISTS ESTAT.nrg_chdd_m_DLP;

            SELECT @Base = MAX(t.Id)
                FROM ESTAT.nrg_chdd_m AS t;

            SET @Cur = CAST(IDENT_CURRENT(N'ESTAT.nrg_chdd_m') AS BIGINT);

            IF (@Cur > ISNULL(@Base, 0))
                BEGIN
                    SET @Base = @Cur;
                END

            SET @Seed = (ISNULL(@Base, 0) / 1000000 + 2) * 1000000;

            -- EXEC (...) takes only literals and variables, so the statement is built here first.
            SET @sql = N'CREATE TABLE ESTAT.nrg_chdd_m_DLP
(
    Id                  INT           IDENTITY(' + CAST(@Seed AS NVARCHAR(20)) + N', 1) NOT NULL,
    RecordDate          DATETIME      NOT NULL,
    API_Log_Id          INT           NULL,
    TimeFrequency       NVARCHAR(150) NULL,
    UnitOfMeasure       NVARCHAR(150) NULL,
    EnergyIndicator     NVARCHAR(150) NULL,
    GeopiliticalEntity  NVARCHAR(150) NULL,
    TimeYear            INT           NOT NULL,
    TimeMonth           INT           NOT NULL,
    Value               FLOAT         NULL,
    FreqCode            VARCHAR(20)   NOT NULL,
    UnitCode            VARCHAR(20)   NOT NULL,
    IndicNrgCode        VARCHAR(20)   NOT NULL,
    GeoCode             VARCHAR(20)   NOT NULL,
    ObsFlag             VARCHAR(10)   NULL,
    ConfStatus          VARCHAR(4)    NULL,
    dlp_last_update DATETIME2(3)  NULL,
    update_timestamp    DATETIME      NULL CONSTRAINT DF_ESTAT_nrg_chdd_m_update_timestamp DEFAULT (GETDATE()),
    IsDLP               BIT           NULL CONSTRAINT DF_ESTAT_nrg_chdd_m_IsDLP DEFAULT (0),
    CONSTRAINT PK_ESTAT_nrg_chdd_m_DLP PRIMARY KEY CLUSTERED (TimeYear, TimeMonth, Id)
);';

            EXEC (@sql);

            -- Copy any DEFAULT the legacy table carries (§13a recorded none).
            SET @sql = NULL;

            SELECT @sql = STRING_AGG(CAST(N'ALTER TABLE ESTAT.nrg_chdd_m_DLP ADD CONSTRAINT ' + QUOTENAME(LEFT(dc.name, 124) + N'_DLP')
                                          + N' DEFAULT ' + dc.definition + N' FOR ' + QUOTENAME(c.name) + N';' AS NVARCHAR(MAX)), NCHAR(10))
                FROM sys.default_constraints AS dc
                    JOIN sys.columns AS c
                        ON  c.object_id = dc.parent_object_id
                        AND c.column_id = dc.parent_column_id
                WHERE dc.parent_object_id = OBJECT_ID(N'ESTAT.nrg_chdd_m');

            IF (@sql IS NOT NULL)
                BEGIN
                    EXEC (@sql);
                END

            PRINT CONCAT(N'H2 part 1a: ESTAT.nrg_chdd_m_DLP created, Id seeded at ', @Seed, N' (legacy max ', @Base, N').');
        END
END TRY
BEGIN CATCH
    SET @Msg = CONCAT(N'H2 part 1a FAILED (Msg ', ERROR_NUMBER(), N'): ', ERROR_MESSAGE(), N' Nothing was swapped; fix and re-run.');

    IF (APPLOCK_MODE(N'public', N'Mako.ESTAT.nrg_chdd_m.Rebuild', N'Session') <> N'NoLock')
        BEGIN
            EXEC sp_releaseapplock @Resource = N'Mako.ESTAT.nrg_chdd_m.Rebuild', @LockOwner = 'Session';
        END

    RAISERROR(N'%s', 16, 1, @Msg);
    SET NOEXEC ON;
END CATCH
GO

-- -------------------------------------------------------------------------------------
-- Part 1b. Fill _DLP from arm's live rows, verify, index.
-- -------------------------------------------------------------------------------------
SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @Filled  BIGINT,
        @ArmLive BIGINT,
        @Msg     NVARCHAR(2048);

BEGIN TRY
    IF (OBJECT_ID(N'ESTAT.nrg_chdd_m_Legacy', N'U') IS NOT NULL)
        BEGIN
            PRINT N'H2 part 1b: the swap has already been done; nothing to fill.';
        END
    ELSE
        BEGIN
            BEGIN TRANSACTION;

            INSERT INTO ESTAT.nrg_chdd_m_DLP WITH (TABLOCK)
            (
                RecordDate, API_Log_Id, TimeFrequency, UnitOfMeasure, EnergyIndicator, GeopiliticalEntity,
                TimeYear, TimeMonth, Value, FreqCode, UnitCode, IndicNrgCode, GeoCode, ObsFlag, ConfStatus,
                dlp_last_update, update_timestamp, IsDLP
            )
                SELECT GETDATE(), NULL, l1.LabelEn, l2.LabelEn, l3.LabelEn, l4.LabelEn,
                       YEAR(a.Period), MONTH(a.Period), CAST(a.ObsValue AS FLOAT), a.Freq, a.Unit, a.IndicNrg, a.Geo, a.ObsFlag, a.ConfStatus,
                       a.ModifiedAtUtc, GETDATE(), 1
                    FROM Eurostat.arm.nrg_chdd_m AS a
                        JOIN Eurostat.arm.DimensionCode AS l1
                            ON  l1.DatasetCode = 'nrg_chdd_m'
                            AND l1.DimensionId = 'freq'
                            AND l1.Code = a.Freq
                        JOIN Eurostat.arm.DimensionCode AS l2
                            ON  l2.DatasetCode = 'nrg_chdd_m'
                            AND l2.DimensionId = 'unit'
                            AND l2.Code = a.Unit
                        JOIN Eurostat.arm.DimensionCode AS l3
                            ON  l3.DatasetCode = 'nrg_chdd_m'
                            AND l3.DimensionId = 'indic_nrg'
                            AND l3.Code = a.IndicNrg
                        JOIN Eurostat.arm.DimensionCode AS l4
                            ON  l4.DatasetCode = 'nrg_chdd_m'
                            AND l4.DimensionId = 'geo'
                            AND l4.Code = a.Geo
                    WHERE a.IsDeleted = 0
                    ORDER BY YEAR(a.Period), MONTH(a.Period), a.Freq, a.Unit, a.IndicNrg, a.Geo;

            SET @Filled = @@ROWCOUNT;

            SELECT @ArmLive = COUNT_BIG(*)
                FROM Eurostat.arm.nrg_chdd_m AS a
                WHERE a.IsDeleted = 0;

            IF (@Filled <> @ArmLive)
                BEGIN
                    SET @Msg = CONCAT(N'H2 part 1b refused: ', @Filled, N' row(s) copied but arm holds ', @ArmLive,
                                      N' live row(s) (a code without a label, or arm changed during the copy). Re-run.');
                    THROW 51680, @Msg, 1;
                END

            CREATE UNIQUE NONCLUSTERED INDEX UX_nrg_chdd_m_NaturalKey
                ON ESTAT.nrg_chdd_m_DLP (TimeYear, TimeMonth, FreqCode, UnitCode, IndicNrgCode, GeoCode);

            CREATE NONCLUSTERED INDEX IX_nrg_chdd_m_dlp_last_update
                ON ESTAT.nrg_chdd_m_DLP (dlp_last_update);

            COMMIT TRANSACTION;

            PRINT CONCAT(N'H2 part 1b: ESTAT.nrg_chdd_m_DLP filled with ', @Filled, N' row(s), one per key, and indexed.');
        END
END TRY
BEGIN CATCH
    IF (XACT_STATE() <> 0)
        BEGIN
            ROLLBACK TRANSACTION;
        END

    SET @Msg = CONCAT(N'H2 part 1b FAILED (Msg ', ERROR_NUMBER(), N'): ', ERROR_MESSAGE(), N' Nothing was swapped; fix and re-run.');

    IF (APPLOCK_MODE(N'public', N'Mako.ESTAT.nrg_chdd_m.Rebuild', N'Session') <> N'NoLock')
        BEGIN
            EXEC sp_releaseapplock @Resource = N'Mako.ESTAT.nrg_chdd_m.Rebuild', @LockOwner = 'Session';
        END

    RAISERROR(N'%s', 16, 1, @Msg);
    SET NOEXEC ON;
END CATCH
GO

-- -------------------------------------------------------------------------------------
-- Part 2. The swap: renames, grants, view refresh and verification in ONE transaction.
-- -------------------------------------------------------------------------------------
SET NOCOUNT ON;
SET XACT_ABORT ON;
-- The renames need a schema-modification lock, which every reader blocks (NOLOCK included).
-- Wait at most 60 s; on timeout (Msg 1222) everything rolls back and the script can be re-run.
SET LOCK_TIMEOUT 60000;

DECLARE @OldPk          SYSNAME,
        @sql            NVARCHAR(MAX),
        @Bad            NVARCHAR(2000),
        @Msg            NVARCHAR(2048),
        @PermsOld       INT,
        @ViewsRefreshed INT,
        @Locked         INT,
        @Cur            BIGINT,
        @Seed           BIGINT;

DECLARE @Views TABLE (ViewName NVARCHAR(300) NOT NULL PRIMARY KEY);

DECLARE @Perms TABLE
(
    Seq            INT           IDENTITY(1, 1) NOT NULL PRIMARY KEY,
    StateDesc      NVARCHAR(60)  NOT NULL,
    PermissionName NVARCHAR(128) NOT NULL,
    Grantee        SYSNAME       NOT NULL,
    ColumnName     SYSNAME       NULL
);

DECLARE @ViewShape TABLE (Ord INT NOT NULL PRIMARY KEY, ColumnName SYSNAME NOT NULL, TypeName SYSNAME NOT NULL, MaxLength SMALLINT NOT NULL);

BEGIN TRY
    IF (OBJECT_ID(N'ESTAT.nrg_chdd_m_Legacy', N'U') IS NOT NULL)
        BEGIN
            PRINT N'H2 part 2: nothing to swap (already done).';
        END
    ELSE IF (OBJECT_ID(N'ESTAT.nrg_chdd_m_DLP', N'U') IS NULL)
        BEGIN
            THROW 51682, N'H2 part 2 refused: ESTAT.nrg_chdd_m_DLP does not exist (Part 1 did not run). Nothing changed.', 1;
        END
    ELSE
        BEGIN
            INSERT INTO @ViewShape (Ord, ColumnName, TypeName, MaxLength)
                VALUES (1, N'Id',                 N'int',      4),
                       (2, N'TimeFrequency',      N'nvarchar', 300),
                       (3, N'UnitOfMeasure',      N'nvarchar', 300),
                       (4, N'EnergyIndicator',    N'nvarchar', 300),
                       (5, N'GeopiliticalEntity', N'nvarchar', 300),
                       (6, N'TimeYear',           N'int',      4),
                       (7, N'TimeMonth',          N'int',      4),
                       (8, N'Value',              N'float',    8);

            -- Captured BEFORE the renames: who reads the table, and which permissions it carries.
            INSERT INTO @Views (ViewName)
                SELECT DISTINCT QUOTENAME(OBJECT_SCHEMA_NAME(d.referencing_id)) + N'.' + QUOTENAME(OBJECT_NAME(d.referencing_id))
                    FROM sys.sql_expression_dependencies AS d
                        JOIN sys.views AS v
                            ON v.object_id = d.referencing_id
                    WHERE d.referenced_id = OBJECT_ID(N'ESTAT.nrg_chdd_m')
                       OR (d.referenced_schema_name = N'ESTAT' AND d.referenced_entity_name = N'nrg_chdd_m');

            INSERT INTO @Perms (StateDesc, PermissionName, Grantee, ColumnName)
                SELECT p.state_desc,
                       p.permission_name,
                       dp.name,
                       CASE WHEN p.minor_id > 0 THEN COL_NAME(p.major_id, p.minor_id) END
                    FROM sys.database_permissions AS p
                        JOIN sys.database_principals AS dp
                            ON dp.principal_id = p.grantee_principal_id
                    WHERE p.class = 1
                      AND p.major_id = OBJECT_ID(N'ESTAT.nrg_chdd_m');

            SET @PermsOld = @@ROWCOUNT;

            SELECT @OldPk = kc.name
                FROM sys.key_constraints AS kc
                WHERE kc.parent_object_id = OBJECT_ID(N'ESTAT.nrg_chdd_m')
                  AND kc.type = 'PK';

            BEGIN TRANSACTION;

            -- Block legacy writers for the duration (and fail fast on the lock timeout). TOP (1),
            -- not TOP (0): a TOP (0) plan never opens the table, so it would take no lock.
            SELECT TOP (1) @Locked = 1
                FROM ESTAT.nrg_chdd_m WITH (TABLOCKX, HOLDLOCK);

            -- No new Id may collide with one the legacy table handed out, even since Part 1.
            SET @Cur = CAST(IDENT_CURRENT(N'ESTAT.nrg_chdd_m') AS BIGINT);
            SET @Seed = CAST(IDENT_SEED(N'ESTAT.nrg_chdd_m_DLP') AS BIGINT);

            IF (@Cur >= @Seed)
                BEGIN
                    ROLLBACK TRANSACTION;
                    SET @Msg = CONCAT(N'H2 swap refused: the legacy identity reached ', @Cur, N', at or above the _DLP seed ', @Seed, N'. Re-run Part 1 to reseed. Nothing changed.');
                    THROW 51684, @Msg, 1;
                END

            EXEC sp_rename N'ESTAT.nrg_chdd_m', N'nrg_chdd_m_Legacy', N'OBJECT';

            IF (@OldPk IS NOT NULL)
                BEGIN
                    DECLARE @OldPkName NVARCHAR(400) = N'ESTAT.' + QUOTENAME(@OldPk);

                    EXEC sp_rename @OldPkName, N'PK_ESTAT_nrg_chdd_m_Legacy', N'OBJECT';
                END

            EXEC sp_rename N'ESTAT.nrg_chdd_m_DLP', N'nrg_chdd_m', N'OBJECT';
            EXEC sp_rename N'ESTAT.PK_ESTAT_nrg_chdd_m_DLP', N'PK_ESTAT_nrg_chdd_m', N'OBJECT';

            -- Re-issue the table's explicit permissions on the new table (§13a: none today).
            SET @sql = NULL;

            SELECT @sql = STRING_AGG(CAST(
                              CASE WHEN p.StateDesc = N'DENY' THEN N'DENY ' ELSE N'GRANT ' END
                            + p.PermissionName + N' ON ESTAT.nrg_chdd_m'
                            + CASE WHEN p.ColumnName IS NOT NULL THEN N' (' + QUOTENAME(p.ColumnName) + N')' ELSE N'' END
                            + N' TO ' + QUOTENAME(p.Grantee)
                            + CASE WHEN p.StateDesc = N'GRANT_WITH_GRANT_OPTION' THEN N' WITH GRANT OPTION' ELSE N'' END
                            + N';' AS NVARCHAR(MAX)), NCHAR(10))
                FROM @Perms AS p;

            IF (@sql IS NOT NULL)
                BEGIN
                    EXEC (@sql);
                END

            SELECT @Bad = STRING_AGG(CONCAT(p.StateDesc, N' ', p.PermissionName, N' TO ', p.Grantee, N' ', p.ColumnName), N'; ')
                FROM @Perms AS p
                WHERE NOT EXISTS (
                        SELECT 1
                            FROM sys.database_permissions AS q
                                JOIN sys.database_principals AS dp
                                    ON dp.principal_id = q.grantee_principal_id
                            WHERE q.class = 1
                              AND q.major_id = OBJECT_ID(N'ESTAT.nrg_chdd_m')
                              AND q.permission_name COLLATE DATABASE_DEFAULT = p.PermissionName
                              AND q.state_desc COLLATE DATABASE_DEFAULT = p.StateDesc
                              AND dp.name = p.Grantee
                              AND ISNULL(COL_NAME(q.major_id, q.minor_id), N'') = ISNULL(p.ColumnName, N'')
                      );

            IF (@Bad IS NOT NULL)
                BEGIN
                    ROLLBACK TRANSACTION;
                    SET @Msg = CONCAT(N'H2 swap ROLLED BACK: permissions missing on the new table: ', @Bad);
                    THROW 51683, @Msg, 1;
                END

            -- Refresh every view that read the table by name (ESTAT.v_nrg_chdd_m at least).
            SET @sql = NULL;

            SELECT @sql = STRING_AGG(CAST(N'EXEC sp_refreshview N''' + REPLACE(v.ViewName, N'''', N'''''') + N''';' AS NVARCHAR(MAX)), NCHAR(10))
                FROM @Views AS v;

            IF (@sql IS NOT NULL)
                BEGIN
                    EXEC (@sql);
                END

            EXEC sp_refreshview N'ESTAT.v_nrg_chdd_m';

            SET @Bad = NULL;

            SELECT @Bad = STRING_AGG(CONCAT(N'#', ISNULL(e.Ord, a.column_id), N' ', ISNULL(e.ColumnName, a.name)), N', ')
                FROM @ViewShape AS e
                    FULL JOIN (
                        SELECT c.column_id, c.name, TYPE_NAME(c.user_type_id) AS TypeName, c.max_length
                            FROM sys.columns AS c
                            WHERE c.object_id = OBJECT_ID(N'ESTAT.v_nrg_chdd_m')
                    ) AS a
                        ON a.column_id = e.Ord
                WHERE e.Ord IS NULL
                   OR a.column_id IS NULL
                   OR a.name <> e.ColumnName
                   OR a.TypeName <> e.TypeName
                   OR a.max_length <> e.MaxLength;

            IF (@Bad IS NOT NULL)
                BEGIN
                    ROLLBACK TRANSACTION;
                    SET @Msg = CONCAT(N'H2 swap ROLLED BACK: ESTAT.v_nrg_chdd_m would change shape: ', @Bad);
                    THROW 51682, @Msg, 1;
                END

            SELECT @ViewsRefreshed = COUNT(*)
                FROM @Views;

            COMMIT TRANSACTION;

            PRINT CONCAT(N'H2 part 2: swap committed - nrg_chdd_m -> nrg_chdd_m_Legacy, _DLP -> nrg_chdd_m; ', @PermsOld,
                         N' permission(s) re-issued; ', @ViewsRefreshed, N' view(s) refreshed.');
        END
END TRY
BEGIN CATCH
    IF (XACT_STATE() <> 0)
        BEGIN
            ROLLBACK TRANSACTION;
        END

    SET @Msg = CONCAT(N'H2 part 2 FAILED (Msg ', ERROR_NUMBER(), N'): ', ERROR_MESSAGE(), N' The swap was rolled back; re-run.');

    IF (APPLOCK_MODE(N'public', N'Mako.ESTAT.nrg_chdd_m.Rebuild', N'Session') <> N'NoLock')
        BEGIN
            EXEC sp_releaseapplock @Resource = N'Mako.ESTAT.nrg_chdd_m.Rebuild', @LockOwner = 'Session';
        END

    RAISERROR(N'%s', 16, 1, @Msg);
    SET NOEXEC ON;
END CATCH
GO

-- -------------------------------------------------------------------------------------
-- Part 3. Gate: the proc below writes the code columns, which only the rebuilt table has.
-- -------------------------------------------------------------------------------------
SET LOCK_TIMEOUT -1;

IF (COL_LENGTH(N'ESTAT.nrg_chdd_m', N'FreqCode') IS NULL
    OR OBJECT_ID(N'ESTAT.nrg_chdd_m_Legacy', N'U') IS NULL)
    BEGIN
        IF (APPLOCK_MODE(N'public', N'Mako.ESTAT.nrg_chdd_m.Rebuild', N'Session') <> N'NoLock')
            BEGIN
                EXEC sp_releaseapplock @Resource = N'Mako.ESTAT.nrg_chdd_m.Rebuild', @LockOwner = 'Session';
            END

        RAISERROR(N'H2: the swap is not in place; the legacy proc was NOT patched.', 16, 1);
        SET NOEXEC ON;
    END
GO

-- -------------------------------------------------------------------------------------
-- Part 4. P8 patch of staging.usp_API_Eurostat_nrg_chdd_m_Process.
-- Body: production's definition captured 2026-12-16 (sys.sql_modules), kept in its original
-- layout so it diffs against the capture. Changed and added lines are marked "DLP".
-- -------------------------------------------------------------------------------------
CREATE OR ALTER PROCEDURE staging.usp_API_Eurostat_nrg_chdd_m_Process
AS
BEGIN

	--RETURN;

	SET NOCOUNT ON;
	SET XACT_ABORT ON;

	DECLARE @API_Log_Id INT = 0,
			@API_Id INT = 39

	-- DLP 2026-12-16 (Eurostat H2, design §9.5 P8): ESTAT.nrg_chdd_m was rebuilt with one row
	-- per key (UX_nrg_chdd_m_NaturalKey). Every staged label is resolved to its code through
	-- Eurostat.arm.DimensionCode, and the MERGE matches on (TimeYear, TimeMonth, codes) - which
	-- also fixes D1 (it compared year with month and appended the whole dataset every day). A
	-- label that does not resolve to exactly one code fails the run loudly (51670).
	-- dlp_last_update is never touched, so Mako.DLP.merge_eurostat resumes after a rollback.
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
						FROM staging.API_Eurostat_nrg_chdd_m AS S
							CROSS APPLY (
								VALUES (N'freq', 'freq', S.freq),
									   (N'unit', 'unit', S.unit),
									   (N'indic_nrg', 'indic_nrg', S.indic_nrg),
									   (N'geo', 'geo', S.geo)
							) AS v (Col, DimId, Label)
						WHERE S.API_Log_Id = @API_Log_Id
						  AND (
								SELECT COUNT(*)
									FROM Eurostat.arm.DimensionCode AS C
									WHERE C.DatasetCode = 'nrg_chdd_m'
									  AND C.DimensionId = v.DimId
									  AND C.LabelEn = v.Label
							  ) <> 1
				) AS x;

			IF (@Unresolved IS NOT NULL)
				BEGIN
					SET @Msg = CONCAT(N'staging.usp_API_Eurostat_nrg_chdd_m_Process: API_Log_Id ', @API_Log_Id,
									  N' has label(s) that do not resolve to exactly one code in Eurostat.arm.DimensionCode: ', @Unresolved,
									  N'. Nothing was written; the run after the DLP loader has seen the label succeeds.');
					THROW 51670, @Msg, 1;
				END

			-- DLP: Src resolves labels to codes and keeps one row per code key (the newest staged).
			;WITH Src AS (
				SELECT	R.RecordDate,
						R.API_Log_Id,
						R.freq,
						R.unit,
						R.indic_nrg,
						R.geo,
						R.time_year,
						R.time_month,
						R.value,
						R.FreqCode,
						R.UnitCode,
						R.IndicNrgCode,
						R.GeoCode
					FROM (
						SELECT	S.RecordDate,
								S.API_Log_Id,
								S.freq,
								S.unit,
								S.indic_nrg,
								S.geo,
								CAST(LEFT(S.time, 4) AS INT) AS time_year,
								CAST(RIGHT(S.time, 2) AS INT) AS time_month,
								S.value,
								Cf.Code AS FreqCode,
								Cu.Code AS UnitCode,
								Ci.Code AS IndicNrgCode,
								Cg.Code AS GeoCode,
								ROW_NUMBER() OVER (PARTITION BY LEFT(S.time, 4), RIGHT(S.time, 2), Cf.Code, Cu.Code, Ci.Code, Cg.Code
												   ORDER BY S.Id DESC) AS RN
							FROM staging.API_Eurostat_nrg_chdd_m AS S
								JOIN Eurostat.arm.DimensionCode AS Cf
									ON  Cf.DatasetCode = 'nrg_chdd_m'
									AND Cf.DimensionId = 'freq'
									AND Cf.LabelEn = S.freq
								JOIN Eurostat.arm.DimensionCode AS Cu
									ON  Cu.DatasetCode = 'nrg_chdd_m'
									AND Cu.DimensionId = 'unit'
									AND Cu.LabelEn = S.unit
								JOIN Eurostat.arm.DimensionCode AS Ci
									ON  Ci.DatasetCode = 'nrg_chdd_m'
									AND Ci.DimensionId = 'indic_nrg'
									AND Ci.LabelEn = S.indic_nrg
								JOIN Eurostat.arm.DimensionCode AS Cg
									ON  Cg.DatasetCode = 'nrg_chdd_m'
									AND Cg.DimensionId = 'geo'
									AND Cg.LabelEn = S.geo
							WHERE S.API_Log_Id = @API_Log_Id
					) AS R
					WHERE R.RN = 1
			)
			MERGE INTO ESTAT.nrg_chdd_m D
			USING Src S ON	S.time_year = D.TimeYear AND
							S.time_month = D.TimeMonth AND			-- DLP: was S.time_year = D.TimeMonth (D1)
							S.FreqCode = D.FreqCode AND				-- DLP: the code key, every dimension
							S.UnitCode = D.UnitCode AND				-- DLP
							S.IndicNrgCode = D.IndicNrgCode AND		-- DLP
							S.GeoCode = D.GeoCode					-- DLP
			WHEN NOT MATCHED THEN
				INSERT (RecordDate, API_Log_Id, TimeFrequency, EnergyIndicator, UnitOfMeasure, GeopiliticalEntity, TimeYear, TimeMonth, Value,
						FreqCode, UnitCode, IndicNrgCode, GeoCode, IsDLP)										-- DLP
				VALUES (S.RecordDate, S.API_Log_Id, S.freq, S.indic_nrg, S.unit, S.geo, S.time_year, S.time_month, S.Value,
						S.FreqCode, S.UnitCode, S.IndicNrgCode, S.GeoCode, 0)									-- DLP
			WHEN MATCHED AND (D.Value IS NULL OR S.value <> D.Value										-- DLP: NULL-safe; labels too
							  OR ISNULL(D.TimeFrequency, N'') <> S.freq COLLATE Latin1_General_BIN2
							  OR ISNULL(D.UnitOfMeasure, N'') <> S.unit COLLATE Latin1_General_BIN2
							  OR ISNULL(D.EnergyIndicator, N'') <> S.indic_nrg COLLATE Latin1_General_BIN2
							  OR ISNULL(D.GeopiliticalEntity, N'') <> S.geo COLLATE Latin1_General_BIN2) THEN
				UPDATE SET	Value = S.Value,
							TimeFrequency = S.freq,				-- DLP
							UnitOfMeasure = S.unit,				-- DLP
							EnergyIndicator = S.indic_nrg,		-- DLP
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
		FROM staging.API_Eurostat_nrg_chdd_m R
				JOIN vendor.API_Info_Log A ON R.API_Log_Id = A.Id
		WHERE (A.IsProcessed = 1 AND R.RecordDate < DATEADD(WEEK, -1, GETDATE())) OR R.RecordDate < DATEADD(MONTH, -1, GETDATE())

END
GO

-- -------------------------------------------------------------------------------------
-- Release the rebuild lock and report.
-- -------------------------------------------------------------------------------------
SET NOCOUNT ON;

IF (APPLOCK_MODE(N'public', N'Mako.ESTAT.nrg_chdd_m.Rebuild', N'Session') <> N'NoLock')
    BEGIN
        EXEC sp_releaseapplock @Resource = N'Mako.ESTAT.nrg_chdd_m.Rebuild', @LockOwner = 'Session';
    END

SELECT OBJECT_NAME(ps.object_id) AS TableName, SUM(ps.row_count) AS RowsNow
    FROM sys.dm_db_partition_stats AS ps
    WHERE ps.index_id IN (0, 1)
      AND ps.object_id IN (OBJECT_ID(N'ESTAT.nrg_chdd_m'), OBJECT_ID(N'ESTAT.nrg_chdd_m_Legacy'))
    GROUP BY ps.object_id;

SELECT OBJECT_NAME(kc.parent_object_id) AS TableName, kc.name AS PrimaryKey
    FROM sys.key_constraints AS kc
    WHERE kc.type = 'PK'
      AND kc.parent_object_id IN (OBJECT_ID(N'ESTAT.nrg_chdd_m'), OBJECT_ID(N'ESTAT.nrg_chdd_m_Legacy'));
GO

SET NOEXEC OFF;
GO
