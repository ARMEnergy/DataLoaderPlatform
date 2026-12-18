USE [Mako];
GO

-- =====================================================================================
-- Eurostat H4 - Mako: the five ESTAT views filter status-only cells (design §9.3, §9.6, E2)
--
-- WHERE IT RUNS    ARMH-OPSDB01 / Mako. 🔒 PROD write: owner only.
-- ORDER (§10)      Step 7, right AFTER H3 (and so after H1/H2), before the switch: from the
--                  switch on, Mako.DLP.merge_eurostat writes status-only cells as rows with
--                  Value NULL, and the views must already hide them.
-- WHAT IT CHANGES  CREATE OR ALTER (permissions are kept) of ESTAT.v_nrg_cb_gasm, v_nrg_ti_gasm,
--                  v_nrg_te_gasm, v_nrg_cb_pem, v_nrg_chdd_m: each adds WHERE Value IS NOT NULL,
--                  so its population stays what the legacy showed - values only. Nothing else
--                  changes: same columns, names, order and types (checked before and after).
--                  The bodies are production's 2026-12-16 text (sys.sql_modules) in its original
--                  layout plus the marked "DLP" lines. No view joins vendor.API_Info_Log or
--                  exposes RecordDate / API_Log_Id (API §11.5), so no ReportDate is added; no
--                  view reads another database, so no new grant is needed (§13a).
--                  v_nrg_chdd_m returns one row per key once H2 has rebuilt its table.
-- RE-RUNNABLE      Yes.
-- REVERT           2026-12-16_MakoEurostatViews_Revert.sql (verbatim 2026-12-16 text). After
--                  the switch the reverted views also show the status-only rows (Value NULL).
-- =====================================================================================

SET NOCOUNT ON;
GO

-- -------------------------------------------------------------------------------------
-- Pre-check: all five views still expose their 2026-12-16 shape.
-- -------------------------------------------------------------------------------------
DECLARE @Bad NVARCHAR(MAX);

DECLARE @Expect TABLE
(
    ViewName   NVARCHAR(128) NOT NULL,
    Ord        INT           NOT NULL,
    ColumnName SYSNAME       NOT NULL,
    TypeName   SYSNAME       NOT NULL,
    MaxLength  SMALLINT      NOT NULL,
    PRIMARY KEY (ViewName, Ord)
);

INSERT INTO @Expect (ViewName, Ord, ColumnName, TypeName, MaxLength)
    VALUES (N'ESTAT.v_nrg_cb_gasm', 1, N'Id',                 N'int',      4),
           (N'ESTAT.v_nrg_cb_gasm', 2, N'EnergyBalance',      N'nvarchar', 300),
           (N'ESTAT.v_nrg_cb_gasm', 3, N'SIEC',               N'nvarchar', 300),
           (N'ESTAT.v_nrg_cb_gasm', 4, N'UnitOfMeasure',      N'nvarchar', 300),
           (N'ESTAT.v_nrg_cb_gasm', 5, N'GeopiliticalEntity', N'nvarchar', 300),
           (N'ESTAT.v_nrg_cb_gasm', 6, N'TimeYear',           N'int',      4),
           (N'ESTAT.v_nrg_cb_gasm', 7, N'TimeMonth',          N'int',      4),
           (N'ESTAT.v_nrg_cb_gasm', 8, N'Value',              N'float',    8),
           (N'ESTAT.v_nrg_ti_gasm', 1, N'Id',                 N'int',      4),
           (N'ESTAT.v_nrg_ti_gasm', 2, N'TimeFrequency',      N'nvarchar', 300),
           (N'ESTAT.v_nrg_ti_gasm', 3, N'SIEC',               N'nvarchar', 300),
           (N'ESTAT.v_nrg_ti_gasm', 4, N'Partner',            N'nvarchar', 300),
           (N'ESTAT.v_nrg_ti_gasm', 5, N'UnitOfMeasure',      N'nvarchar', 300),
           (N'ESTAT.v_nrg_ti_gasm', 6, N'GeopiliticalEntity', N'nvarchar', 300),
           (N'ESTAT.v_nrg_ti_gasm', 7, N'TimeYear',           N'int',      4),
           (N'ESTAT.v_nrg_ti_gasm', 8, N'TimeMonth',          N'int',      4),
           (N'ESTAT.v_nrg_ti_gasm', 9, N'Value',              N'float',    8),
           (N'ESTAT.v_nrg_te_gasm', 1, N'Id',                 N'int',      4),
           (N'ESTAT.v_nrg_te_gasm', 2, N'TimeFrequency',      N'nvarchar', 300),
           (N'ESTAT.v_nrg_te_gasm', 3, N'SIEC',               N'nvarchar', 300),
           (N'ESTAT.v_nrg_te_gasm', 4, N'Partner',            N'nvarchar', 300),
           (N'ESTAT.v_nrg_te_gasm', 5, N'UnitOfMeasure',      N'nvarchar', 300),
           (N'ESTAT.v_nrg_te_gasm', 6, N'GeopiliticalEntity', N'nvarchar', 300),
           (N'ESTAT.v_nrg_te_gasm', 7, N'TimeYear',           N'int',      4),
           (N'ESTAT.v_nrg_te_gasm', 8, N'TimeMonth',          N'int',      4),
           (N'ESTAT.v_nrg_te_gasm', 9, N'Value',              N'float',    8),
           (N'ESTAT.v_nrg_cb_pem',  1, N'Id',                 N'int',      4),
           (N'ESTAT.v_nrg_cb_pem',  2, N'TimeFrequency',      N'nvarchar', 300),
           (N'ESTAT.v_nrg_cb_pem',  3, N'SIEC',               N'nvarchar', 300),
           (N'ESTAT.v_nrg_cb_pem',  4, N'UnitOfMeasure',      N'nvarchar', 300),
           (N'ESTAT.v_nrg_cb_pem',  5, N'GeopiliticalEntity', N'nvarchar', 300),
           (N'ESTAT.v_nrg_cb_pem',  6, N'TimeYear',           N'int',      4),
           (N'ESTAT.v_nrg_cb_pem',  7, N'TimeMonth',          N'int',      4),
           (N'ESTAT.v_nrg_cb_pem',  8, N'Value',              N'float',    8),
           (N'ESTAT.v_nrg_chdd_m',  1, N'Id',                 N'int',      4),
           (N'ESTAT.v_nrg_chdd_m',  2, N'TimeFrequency',      N'nvarchar', 300),
           (N'ESTAT.v_nrg_chdd_m',  3, N'UnitOfMeasure',      N'nvarchar', 300),
           (N'ESTAT.v_nrg_chdd_m',  4, N'EnergyIndicator',    N'nvarchar', 300),
           (N'ESTAT.v_nrg_chdd_m',  5, N'GeopiliticalEntity', N'nvarchar', 300),
           (N'ESTAT.v_nrg_chdd_m',  6, N'TimeYear',           N'int',      4),
           (N'ESTAT.v_nrg_chdd_m',  7, N'TimeMonth',          N'int',      4),
           (N'ESTAT.v_nrg_chdd_m',  8, N'Value',              N'float',    8);

SELECT @Bad = STRING_AGG(CAST(CONCAT(ISNULL(e.ViewName, a.ViewName), N'#', ISNULL(e.Ord, a.column_id), N' ', ISNULL(e.ColumnName, a.name)) AS NVARCHAR(MAX)), N', ')
    FROM @Expect AS e
        FULL JOIN (
            SELECT v.ViewName, c.column_id, c.name, TYPE_NAME(c.user_type_id) AS TypeName, c.max_length
                FROM (
                    VALUES (N'ESTAT.v_nrg_cb_gasm'), (N'ESTAT.v_nrg_ti_gasm'), (N'ESTAT.v_nrg_te_gasm'),
                           (N'ESTAT.v_nrg_cb_pem'), (N'ESTAT.v_nrg_chdd_m')
                ) AS v (ViewName)
                    JOIN sys.columns AS c
                        ON c.object_id = OBJECT_ID(v.ViewName)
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
        -- RAISERROR takes no (MAX) argument.
        DECLARE @Shown NVARCHAR(1500) = LEFT(@Bad, 1500);

        RAISERROR(N'H4 refused, no view changed: a view no longer has its 2026-12-16 shape: %s.', 16, 1, @Shown);
        SET NOEXEC ON;
    END
GO

CREATE OR ALTER VIEW ESTAT.v_nrg_cb_gasm
AS
-- DLP 2026-12-16 (Eurostat H4, design §9.3, E2): status-only cells are stored with Value NULL
-- and their flag; the view shows values only, as the legacy did.
SELECT Id,
       EnergyBalance,
       SIEC,
       UnitOfMeasure,
       GeopiliticalEntity,
       TimeYear,
       TimeMonth,
       Value
	FROM ESTAT.nrg_cb_gasm
	WHERE Value IS NOT NULL		-- DLP
GO

CREATE OR ALTER VIEW ESTAT.v_nrg_ti_gasm
AS
-- DLP 2026-12-16 (Eurostat H4, design §9.3, E2): values only.
SELECT Id,
       TimeFrequency,
       SIEC,
       Partner,
       UnitOfMeasure,
       GeopiliticalEntity,
       TimeYear,
       TimeMonth,
       Value
	FROM ESTAT.nrg_ti_gasm
	WHERE Value IS NOT NULL		-- DLP
GO

CREATE OR ALTER VIEW ESTAT.v_nrg_te_gasm
AS
-- DLP 2026-12-16 (Eurostat H4, design §9.3, E2): values only.
SELECT Id,
       TimeFrequency,
       SIEC,
       Partner,
       UnitOfMeasure,
       GeopiliticalEntity,
       TimeYear,
       TimeMonth,
       Value
	FROM ESTAT.nrg_te_gasm
	WHERE Value IS NOT NULL		-- DLP
GO

CREATE OR ALTER VIEW ESTAT.v_nrg_cb_pem
AS
-- DLP 2026-12-16 (Eurostat H4, design §9.3, E2): values only.
SELECT Id,
       TimeFrequency,
       SIEC,
       UnitOfMeasure,
       GeopiliticalEntity,
       TimeYear,
       TimeMonth,
       Value
	FROM ESTAT.nrg_cb_pem
	WHERE Value IS NOT NULL		-- DLP
GO

CREATE OR ALTER VIEW ESTAT.v_nrg_chdd_m
AS
-- DLP 2026-12-16 (Eurostat H4, design §9.3, E2): values only (chdd has no status-only cells
-- today); one row per key since H2.
SELECT Id,
       TimeFrequency,
       UnitOfMeasure,
       EnergyIndicator,
       GeopiliticalEntity,
       TimeYear,
       TimeMonth,
       Value
	FROM ESTAT.nrg_chdd_m
	WHERE Value IS NOT NULL		-- DLP
GO

-- -------------------------------------------------------------------------------------
-- Post-check: the same names, order and types.
-- -------------------------------------------------------------------------------------
DECLARE @Bad NVARCHAR(MAX);

DECLARE @Expect TABLE
(
    ViewName   NVARCHAR(128) NOT NULL,
    Ord        INT           NOT NULL,
    ColumnName SYSNAME       NOT NULL,
    TypeName   SYSNAME       NOT NULL,
    MaxLength  SMALLINT      NOT NULL,
    PRIMARY KEY (ViewName, Ord)
);

INSERT INTO @Expect (ViewName, Ord, ColumnName, TypeName, MaxLength)
    VALUES (N'ESTAT.v_nrg_cb_gasm', 1, N'Id',                 N'int',      4),
           (N'ESTAT.v_nrg_cb_gasm', 2, N'EnergyBalance',      N'nvarchar', 300),
           (N'ESTAT.v_nrg_cb_gasm', 3, N'SIEC',               N'nvarchar', 300),
           (N'ESTAT.v_nrg_cb_gasm', 4, N'UnitOfMeasure',      N'nvarchar', 300),
           (N'ESTAT.v_nrg_cb_gasm', 5, N'GeopiliticalEntity', N'nvarchar', 300),
           (N'ESTAT.v_nrg_cb_gasm', 6, N'TimeYear',           N'int',      4),
           (N'ESTAT.v_nrg_cb_gasm', 7, N'TimeMonth',          N'int',      4),
           (N'ESTAT.v_nrg_cb_gasm', 8, N'Value',              N'float',    8),
           (N'ESTAT.v_nrg_ti_gasm', 1, N'Id',                 N'int',      4),
           (N'ESTAT.v_nrg_ti_gasm', 2, N'TimeFrequency',      N'nvarchar', 300),
           (N'ESTAT.v_nrg_ti_gasm', 3, N'SIEC',               N'nvarchar', 300),
           (N'ESTAT.v_nrg_ti_gasm', 4, N'Partner',            N'nvarchar', 300),
           (N'ESTAT.v_nrg_ti_gasm', 5, N'UnitOfMeasure',      N'nvarchar', 300),
           (N'ESTAT.v_nrg_ti_gasm', 6, N'GeopiliticalEntity', N'nvarchar', 300),
           (N'ESTAT.v_nrg_ti_gasm', 7, N'TimeYear',           N'int',      4),
           (N'ESTAT.v_nrg_ti_gasm', 8, N'TimeMonth',          N'int',      4),
           (N'ESTAT.v_nrg_ti_gasm', 9, N'Value',              N'float',    8),
           (N'ESTAT.v_nrg_te_gasm', 1, N'Id',                 N'int',      4),
           (N'ESTAT.v_nrg_te_gasm', 2, N'TimeFrequency',      N'nvarchar', 300),
           (N'ESTAT.v_nrg_te_gasm', 3, N'SIEC',               N'nvarchar', 300),
           (N'ESTAT.v_nrg_te_gasm', 4, N'Partner',            N'nvarchar', 300),
           (N'ESTAT.v_nrg_te_gasm', 5, N'UnitOfMeasure',      N'nvarchar', 300),
           (N'ESTAT.v_nrg_te_gasm', 6, N'GeopiliticalEntity', N'nvarchar', 300),
           (N'ESTAT.v_nrg_te_gasm', 7, N'TimeYear',           N'int',      4),
           (N'ESTAT.v_nrg_te_gasm', 8, N'TimeMonth',          N'int',      4),
           (N'ESTAT.v_nrg_te_gasm', 9, N'Value',              N'float',    8),
           (N'ESTAT.v_nrg_cb_pem',  1, N'Id',                 N'int',      4),
           (N'ESTAT.v_nrg_cb_pem',  2, N'TimeFrequency',      N'nvarchar', 300),
           (N'ESTAT.v_nrg_cb_pem',  3, N'SIEC',               N'nvarchar', 300),
           (N'ESTAT.v_nrg_cb_pem',  4, N'UnitOfMeasure',      N'nvarchar', 300),
           (N'ESTAT.v_nrg_cb_pem',  5, N'GeopiliticalEntity', N'nvarchar', 300),
           (N'ESTAT.v_nrg_cb_pem',  6, N'TimeYear',           N'int',      4),
           (N'ESTAT.v_nrg_cb_pem',  7, N'TimeMonth',          N'int',      4),
           (N'ESTAT.v_nrg_cb_pem',  8, N'Value',              N'float',    8),
           (N'ESTAT.v_nrg_chdd_m',  1, N'Id',                 N'int',      4),
           (N'ESTAT.v_nrg_chdd_m',  2, N'TimeFrequency',      N'nvarchar', 300),
           (N'ESTAT.v_nrg_chdd_m',  3, N'UnitOfMeasure',      N'nvarchar', 300),
           (N'ESTAT.v_nrg_chdd_m',  4, N'EnergyIndicator',    N'nvarchar', 300),
           (N'ESTAT.v_nrg_chdd_m',  5, N'GeopiliticalEntity', N'nvarchar', 300),
           (N'ESTAT.v_nrg_chdd_m',  6, N'TimeYear',           N'int',      4),
           (N'ESTAT.v_nrg_chdd_m',  7, N'TimeMonth',          N'int',      4),
           (N'ESTAT.v_nrg_chdd_m',  8, N'Value',              N'float',    8);

SELECT @Bad = STRING_AGG(CAST(CONCAT(ISNULL(e.ViewName, a.ViewName), N'#', ISNULL(e.Ord, a.column_id), N' ', ISNULL(e.ColumnName, a.name)) AS NVARCHAR(MAX)), N', ')
    FROM @Expect AS e
        FULL JOIN (
            SELECT v.ViewName, c.column_id, c.name, TYPE_NAME(c.user_type_id) AS TypeName, c.max_length
                FROM (
                    VALUES (N'ESTAT.v_nrg_cb_gasm'), (N'ESTAT.v_nrg_ti_gasm'), (N'ESTAT.v_nrg_te_gasm'),
                           (N'ESTAT.v_nrg_cb_pem'), (N'ESTAT.v_nrg_chdd_m')
                ) AS v (ViewName)
                    JOIN sys.columns AS c
                        ON c.object_id = OBJECT_ID(v.ViewName)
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
        DECLARE @Shown NVARCHAR(1500) = LEFT(@Bad, 1500);

        RAISERROR(N'H4 post-check FAILED: a view changed a column (%s). Run 2026-12-16_MakoEurostatViews_Revert.sql.', 16, 1, @Shown);
    END
ELSE
    BEGIN
        PRINT N'H4: five views re-defined with WHERE Value IS NOT NULL; names, order and types unchanged.';
    END
GO

SET NOEXEC OFF;
GO
