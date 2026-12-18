USE [Mako];
GO

-- =====================================================================================
-- TCEnergy H7 - Mako: the four consumer views (design §9.6, §9.7 H7, TC3; facts §13a items 1, 2)
--
-- WHERE IT RUNS    ARMH-OPSDB01 / Mako. 🔒 PROD write: owner / DBA only.
-- ORDER (§10)      Step 7: H5 -> H6 -> H7 -> H7b, in the cutover window, after H1-H4 (it reads
--                  their columns). H7b replaces H7's #16 filter right after.
-- WHAT IT CHANGES  ONE transaction, CREATE OR ALTER / sp_refreshview only (permissions kept; no
--                  view is dropped, renamed or re-created):
--   vendor.v_TC_Energy_Gas_Day_Summary  the vendor.API_Info_Log join is gone - ReportDate is the
--       table's own column (equal on 128,133/128,133 rows, API §7.2); WHERE IsLegacySignConvention
--       = 0 hides the old-convention gas days the merge adds (2021-09-10..11-14, TC6) until H7b
--       normalises them.
--   canada.V_NGTL_GP_MMCF               the join is gone (equal on 59,018/59,018 rows). Published
--       signs until H7b.
--   canada.V_TC_Energy_NGTL_Transport   the 12 text columns (<Area>CGDText / <Area>NGDText) and
--       PublishedAt are APPENDED at the end (TC3); the existing 26 columns are unchanged.
--   canada.V_TC_Energy_NGTL_Outages     definition unchanged; sp_refreshview only. ⚠ It carries the
--       WCSB dashboard's grant: refreshing keeps it.
--   Each view keeps its columns, order and types (checked before and after); the transaction ends
--   with the grant post-check and rolls back on any failure.
-- RE-RUNNABLE      Yes.
-- REVERT           2026-12-16_MakoTcEnergyViews_Revert.sql restores all four verbatim from the
--                  2026-12-16 capture (it also undoes H7b). ⚠ The reverted #16 and #23 views INNER
--                  JOIN vendor.API_Info_Log, so they hide every row the merges wrote (API_Log_Id
--                  NULL): revert only before the switch, or together with a full rollback (§9.8).
-- =====================================================================================

SET NOCOUNT ON;
GO

-- -------------------------------------------------------------------------------------
-- Preconditions: H1, H2 and H4 have run; the views still expose the 2026-12-16 shape (or this
-- script's own, on a re-run); the WCSB dashboard grants exist.
-- -------------------------------------------------------------------------------------
DECLARE @Problems      NVARCHAR(4000) = N'',
        @Bad           NVARCHAR(2000),
        @MissingGrants NVARCHAR(1000);

IF (OBJECT_ID(N'vendor.v_TC_Energy_Gas_Day_Summary', N'V') IS NULL
    OR OBJECT_ID(N'canada.V_NGTL_GP_MMCF', N'V') IS NULL
    OR OBJECT_ID(N'canada.V_TC_Energy_NGTL_Transport', N'V') IS NULL
    OR OBJECT_ID(N'canada.V_TC_Energy_NGTL_Outages', N'V') IS NULL)
    BEGIN
        SET @Problems += N' One of the four views is missing.';
    END

IF (COL_LENGTH(N'vendor.TC_Energy_Gas_Day_Summary', N'IsLegacySignConvention') IS NULL
    OR COL_LENGTH(N'canada.NGTL_GP_MMCF', N'IsLegacySignConvention') IS NULL
    OR COL_LENGTH(N'canada.TC_Energy_NGTL_E6M3', N'UsjrNGDText') IS NULL
    OR COL_LENGTH(N'canada.TC_Energy_NGTL_E6M3', N'PublishedAt') IS NULL)
    BEGIN
        SET @Problems += N' The new table columns are missing (run H1, H2 and H4 first).';
    END

-- The view columns as captured 2026-12-16 (Transport: its first 26; more are allowed only on a re-run).
DECLARE @Expect TABLE
(
    ViewName   SYSNAME  NOT NULL,
    Ord        INT      NOT NULL,
    ColumnName SYSNAME  NOT NULL,
    TypeName   SYSNAME  NOT NULL,
    MaxLength  SMALLINT NOT NULL
);

INSERT INTO @Expect (ViewName, Ord, ColumnName, TypeName, MaxLength)
    VALUES (N'vendor.v_TC_Energy_Gas_Day_Summary', 1, N'Id',              N'int',     4),
           (N'vendor.v_TC_Energy_Gas_Day_Summary', 2, N'ReportDate',      N'date',    3),
           (N'vendor.v_TC_Energy_Gas_Day_Summary', 3, N'Group',           N'varchar', 150),
           (N'vendor.v_TC_Energy_Gas_Day_Summary', 4, N'Category',        N'varchar', 150),
           (N'vendor.v_TC_Energy_Gas_Day_Summary', 5, N'Value',           N'float',   8),
           (N'canada.V_NGTL_GP_MMCF',              1, N'Id',              N'int',     4),
           (N'canada.V_NGTL_GP_MMCF',              2, N'ReportDate',      N'date',    3),
           (N'canada.V_NGTL_GP_MMCF',              3, N'VolumeSummary',   N'varchar', 150),
           (N'canada.V_NGTL_GP_MMCF',              4, N'ProratedNOM',     N'float',   8),
           (N'canada.V_NGTL_GP_MMCF',              5, N'ExtrapolatedVOL', N'float',   8),
           (N'canada.V_NGTL_GP_MMCF',              6, N'800NOM',          N'float',   8),
           (N'canada.V_TC_Energy_NGTL_Transport',  1, N'Id',              N'int',     4),
           (N'canada.V_TC_Energy_NGTL_Transport',  2, N'ScheduledDate',   N'date',    3);

INSERT INTO @Expect (ViewName, Ord, ColumnName, TypeName, MaxLength)
    SELECT N'canada.V_TC_Energy_NGTL_Transport', 2 + 4 * (a.I - 1) + m.J, a.A + m.M, N'float', 8
        FROM (
            VALUES (1, N'Egat'), (2, N'FoothillsSk'), (3, N'Wgat'), (4, N'FoothillsBc'), (5, N'Neda'), (6, N'Usjr')
        ) AS a (I, A)
            CROSS JOIN (
                VALUES (1, N'CGD'), (2, N'CGDFT'), (3, N'CGDIT'), (4, N'NGD')
            ) AS m (J, M);

INSERT INTO @Expect (ViewName, Ord, ColumnName, TypeName, MaxLength)
    SELECT N'canada.V_TC_Energy_NGTL_Outages', c.column_id, c.name, TYPE_NAME(c.user_type_id), c.max_length
        FROM sys.columns AS c
        WHERE c.object_id = OBJECT_ID(N'canada.V_TC_Energy_NGTL_Outages');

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
                WHERE (c.object_id = OBJECT_ID(N'vendor.v_TC_Energy_Gas_Day_Summary') AND c.column_id > 5)
                   OR (c.object_id = OBJECT_ID(N'canada.V_NGTL_GP_MMCF') AND c.column_id > 6)
                   OR (c.object_id = OBJECT_ID(N'canada.V_TC_Energy_NGTL_Outages') AND c.column_id > 28)
        )
    OR (
            SELECT COUNT(*)
                FROM sys.columns AS c
                WHERE c.object_id = OBJECT_ID(N'canada.V_TC_Energy_NGTL_Transport')
        ) NOT IN (26, 39))
    BEGIN
        SET @Problems += CONCAT(N' A view no longer has the 2026-12-16 shape: ', ISNULL(LEFT(@Bad, 600), N'unexpected column count'), N'.');
    END

SELECT @MissingGrants = STRING_AGG(CONCAT(g.PrincipalName, N' SELECT on ', g.ObjectName), N'; ')
    FROM (
        VALUES (N'ARM\svc_WCSBDshBrd-Dev', N'canada.NGTL_GP_MMCF'),
               (N'ARM\svc_WCSBDshBrd-Prd', N'canada.NGTL_GP_MMCF'),
               (N'ARM\svc_WCSBDshBrd-Dev', N'canada.V_TC_Energy_NGTL_Outages'),
               (N'ARM\svc_WCSBDshBrd-Prd', N'canada.V_TC_Energy_NGTL_Outages')
    ) AS g (PrincipalName, ObjectName)
    WHERE NOT EXISTS (
            SELECT 1
                FROM sys.database_permissions AS p
                    JOIN sys.database_principals AS dp
                        ON dp.principal_id = p.grantee_principal_id
                WHERE p.class = 1
                  AND p.major_id = OBJECT_ID(g.ObjectName)
                  AND p.minor_id = 0
                  AND p.permission_name = N'SELECT'
                  AND p.state IN ('G', 'W')
                  AND dp.name COLLATE DATABASE_DEFAULT = g.PrincipalName
          );

IF (@MissingGrants IS NOT NULL)
    BEGIN
        SET @Problems += CONCAT(N' The WCSB dashboard grants are ALREADY missing (', @MissingGrants, N'); restore them first.');
    END

IF (@Problems <> N'')
    BEGIN
        RAISERROR(N'H7 refused, no view changed:%s', 16, 1, @Problems);
        SET NOEXEC ON;
    END
GO

-- -------------------------------------------------------------------------------------
-- The change: one transaction. Each definition is built in a variable and run with EXEC (@v)
-- (EXEC (...) takes only literals and variables), so all four commit or none does.
-- -------------------------------------------------------------------------------------
SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @v             NVARCHAR(MAX),
        @MissingGrants NVARCHAR(1000),
        @Bad           NVARCHAR(2000),
        @Msg           NVARCHAR(2048);

BEGIN TRY
    BEGIN TRANSACTION;

    SET @v = N'CREATE OR ALTER VIEW vendor.v_TC_Energy_Gas_Day_Summary
AS
-- DLP 2026-12-16 (TCEnergy H7, design §9.6): no vendor.API_Info_Log join - ReportDate is the
-- table''s own column (the gas day; equal on 128,133/128,133 rows, API §7.2). Gas days in the old
-- sign convention (<= 2021-11-14, added by DLP.merge_tcenergy, TC6) are hidden until H7b
-- normalises them.
SELECT T.Id,
       T.ReportDate,
       T.[Group],
       T.Category,
       T.Value
    FROM vendor.TC_Energy_Gas_Day_Summary T
    WHERE T.IsLegacySignConvention = 0;';
    EXEC (@v);

    SET @v = N'CREATE OR ALTER VIEW canada.V_NGTL_GP_MMCF
AS
-- DLP 2026-12-16 (TCEnergy H7, design §9.6): no vendor.API_Info_Log join - ReportDate is the
-- table''s own column (the as-of date = gas day + 1; equal on 59,018/59,018 rows, API §7.2).
-- Signs as published until H7b.
SELECT N.Id,
       N.ReportDate,
       N.VolumeSummary,
       N.ProratedNOM,
       N.ExtrapolatedVOL,
       N.[800NOM]
    FROM canada.NGTL_GP_MMCF N;';
    EXEC (@v);

    SET @v = N'CREATE OR ALTER VIEW canada.V_TC_Energy_NGTL_Transport
AS
-- DLP 2026-12-16 (TCEnergy H7, design §9.6, TC3): the 26 original columns unchanged; the 12 text
-- columns (canonical published text, '''' = blank = unrestricted) and PublishedAt (the version''s
-- HTTP Last-Modified, Central; NULL for a history-file-only version) APPENDED. Neda* = the area the
-- vendor displays as OSDA. Numeric columns are NULL (not 0) when unrestricted or not numeric.
SELECT Id,
       ScheduledDate,
       EgatCGD,
       EgatCGDFT,
       EgatCGDIT,
       EgatNGD,
       FoothillsSkCGD,
       FoothillsSkCGDFT,
       FoothillsSkCGDIT,
       FoothillsSkNGD,
       WgatCGD,
       WgatCGDFT,
       WgatCGDIT,
       WgatNGD,
       FoothillsBcCGD,
       FoothillsBcCGDFT,
       FoothillsBcCGDIT,
       FoothillsBcNGD,
       NedaCGD,
       NedaCGDFT,
       NedaCGDIT,
       NedaNGD,
       UsjrCGD,
       UsjrCGDFT,
       UsjrCGDIT,
       UsjrNGD,
       EgatCGDText,
       EgatNGDText,
       FoothillsSkCGDText,
       FoothillsSkNGDText,
       WgatCGDText,
       WgatNGDText,
       FoothillsBcCGDText,
       FoothillsBcNGDText,
       NedaCGDText,
       NedaNGDText,
       UsjrCGDText,
       UsjrNGDText,
       PublishedAt
    FROM canada.TC_Energy_NGTL_E6M3;';
    EXEC (@v);

    -- The WCSB dashboard's view: definition unchanged, metadata refreshed, grant kept.
    EXEC sp_refreshview N'canada.V_TC_Energy_NGTL_Outages';

    -- Post-check 1: the original columns keep their names, order and types.
    DECLARE @Expect TABLE
    (
        ViewName   SYSNAME  NOT NULL,
        Ord        INT      NOT NULL,
        ColumnName SYSNAME  NOT NULL,
        TypeName   SYSNAME  NOT NULL
    );

    INSERT INTO @Expect (ViewName, Ord, ColumnName, TypeName)
        VALUES (N'vendor.v_TC_Energy_Gas_Day_Summary', 1, N'Id',              N'int'),
               (N'vendor.v_TC_Energy_Gas_Day_Summary', 2, N'ReportDate',      N'date'),
               (N'vendor.v_TC_Energy_Gas_Day_Summary', 3, N'Group',           N'varchar'),
               (N'vendor.v_TC_Energy_Gas_Day_Summary', 4, N'Category',        N'varchar'),
               (N'vendor.v_TC_Energy_Gas_Day_Summary', 5, N'Value',           N'float'),
               (N'canada.V_NGTL_GP_MMCF',              1, N'Id',              N'int'),
               (N'canada.V_NGTL_GP_MMCF',              2, N'ReportDate',      N'date'),
               (N'canada.V_NGTL_GP_MMCF',              3, N'VolumeSummary',   N'varchar'),
               (N'canada.V_NGTL_GP_MMCF',              4, N'ProratedNOM',     N'float'),
               (N'canada.V_NGTL_GP_MMCF',              5, N'ExtrapolatedVOL', N'float'),
               (N'canada.V_NGTL_GP_MMCF',              6, N'800NOM',          N'float'),
               (N'canada.V_TC_Energy_NGTL_Transport',  1, N'Id',              N'int'),
               (N'canada.V_TC_Energy_NGTL_Transport',  2, N'ScheduledDate',   N'date'),
               (N'canada.V_TC_Energy_NGTL_Transport', 39, N'PublishedAt',     N'datetimeoffset');

    INSERT INTO @Expect (ViewName, Ord, ColumnName, TypeName)
        SELECT N'canada.V_TC_Energy_NGTL_Transport', 2 + 4 * (a.I - 1) + m.J, a.A + m.M, N'float'
            FROM (
                VALUES (1, N'Egat'), (2, N'FoothillsSk'), (3, N'Wgat'), (4, N'FoothillsBc'), (5, N'Neda'), (6, N'Usjr')
            ) AS a (I, A)
                CROSS JOIN (
                    VALUES (1, N'CGD'), (2, N'CGDFT'), (3, N'CGDIT'), (4, N'NGD')
                ) AS m (J, M);

    INSERT INTO @Expect (ViewName, Ord, ColumnName, TypeName)
        SELECT N'canada.V_TC_Energy_NGTL_Transport', 26 + 2 * (a.I - 1) + m.J, a.A + m.M, N'nvarchar'
            FROM (
                VALUES (1, N'Egat'), (2, N'FoothillsSk'), (3, N'Wgat'), (4, N'FoothillsBc'), (5, N'Neda'), (6, N'Usjr')
            ) AS a (I, A)
                CROSS JOIN (
                    VALUES (1, N'CGDText'), (2, N'NGDText')
                ) AS m (J, M);

    SELECT @Bad = STRING_AGG(CONCAT(e.ViewName, N'#', e.Ord, N' ', e.ColumnName), N', ')
        FROM @Expect AS e
            LEFT JOIN sys.columns AS c
                ON  c.object_id = OBJECT_ID(e.ViewName)
                AND c.column_id = e.Ord
        WHERE c.column_id IS NULL
           OR c.name <> e.ColumnName
           OR TYPE_NAME(c.user_type_id) <> e.TypeName;

    IF (@Bad IS NOT NULL)
        BEGIN
            SET @Msg = CONCAT(N'H7 post-check FAILED: a view column changed (', LEFT(@Bad, 1200), N'). Rolled back.');
            THROW 51726, @Msg, 1;
        END

    -- Post-check 2: the WCSB dashboard grants, inside the transaction (§9.7).
    SELECT @MissingGrants = STRING_AGG(CONCAT(g.PrincipalName, N' SELECT on ', g.ObjectName), N'; ')
        FROM (
            VALUES (N'ARM\svc_WCSBDshBrd-Dev', N'canada.NGTL_GP_MMCF'),
                   (N'ARM\svc_WCSBDshBrd-Prd', N'canada.NGTL_GP_MMCF'),
                   (N'ARM\svc_WCSBDshBrd-Dev', N'canada.V_TC_Energy_NGTL_Outages'),
                   (N'ARM\svc_WCSBDshBrd-Prd', N'canada.V_TC_Energy_NGTL_Outages')
        ) AS g (PrincipalName, ObjectName)
        WHERE NOT EXISTS (
                SELECT 1
                    FROM sys.database_permissions AS p
                        JOIN sys.database_principals AS dp
                            ON dp.principal_id = p.grantee_principal_id
                    WHERE p.class = 1
                      AND p.major_id = OBJECT_ID(g.ObjectName)
                      AND p.minor_id = 0
                      AND p.permission_name = N'SELECT'
                      AND p.state IN ('G', 'W')
                      AND dp.name COLLATE DATABASE_DEFAULT = g.PrincipalName
              );

    IF (@MissingGrants IS NOT NULL)
        BEGIN
            SET @Msg = CONCAT(N'H7: GRANT POST-CHECK FAILED (', @MissingGrants, N'). Rolled back.');
            THROW 51729, @Msg, 1;
        END

    COMMIT TRANSACTION;

    PRINT N'H7: #16 and #23 views no longer join vendor.API_Info_Log (#16 hides old-convention days until H7b); Transport has the 13 appended columns; Outages refreshed; WCSB dashboard grants intact.';
END TRY
BEGIN CATCH
    IF (XACT_STATE() <> 0)
        BEGIN
            ROLLBACK TRANSACTION;
        END

    SET @Msg = CONCAT(N'H7 FAILED (', ERROR_NUMBER(), N'): ', ERROR_MESSAGE(), N' No view changed.');
    RAISERROR(N'%s', 16, 1, @Msg);
END CATCH
GO

SET NOEXEC OFF;
GO
