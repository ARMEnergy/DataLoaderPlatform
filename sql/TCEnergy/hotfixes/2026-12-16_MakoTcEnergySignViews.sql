USE [Mako];
GO

-- =====================================================================================
-- TCEnergy H7b - Mako: sign normalisation in the #16 and #23 views (design T2, §3.3, §9.6 H7b,
-- TC6, TC11; facts §13a item 2)
--
-- WHERE IT RUNS    ARMH-OPSDB01 / Mako (reads TCEnergy.arm.GdsrFieldSign / GdsrField read-only).
--                  🔒 PROD write: owner / DBA only.
-- ORDER (§10)      Step 7, right after H7, in the cutover window (§13a item 2 is closed).
-- WHAT IT CHANGES  ONE transaction, CREATE OR ALTER only (permissions kept):
--   vendor.v_TC_Energy_Gas_Day_Summary  H7's "WHERE IsLegacySignConvention = 0" is replaced by
--       Value * -1 for old-convention rows whose Category is on the Json flip list; every row shows.
--   canada.V_NGTL_GP_MMCF               ProratedNOM, ExtrapolatedVOL and [800NOM] * -1 for
--       old-convention rows whose VolumeSummary is on the Html flip list.
--   The flip lists are GENERATED here from TCEnergy.arm.GdsrFieldSign - ONE factor per (source,
--   field): Source 'Json' -> the #16 view (by MakoCategory), Source 'Html' -> the #23 view (by
--   GpMmcfLabel), LegacySignFactor = -1 only - and the script REFUSES unless each generated list
--   equals the design's 12 entries (§9.6) exactly. Inlining is safe: no new old-convention data can
--   ever arrive. storageReceipts is on the Html list only (the JSON is positive in both eras).
--   NOT normalised, documented in both views (TC11, factor NULL): willowValley, totalSDAccount,
--   totalOBAAccount.
--   Readers of the TABLE canada.NGTL_GP_MMCF (the WCSB dashboard) keep seeing published signs.
--   Columns, order and types are unchanged (checked); Value / the three NOM columns stay FLOAT
--   (their nullability metadata may change, §13 item 15). Ends with the grant post-check.
-- RE-RUNNABLE      Yes.
-- REVERT           Re-run H7 (back to H7's filter and published signs), or
--                  2026-12-16_MakoTcEnergyViews_Revert.sql for the 2026-12-16 definitions (with the
--                  warning in its header).
-- =====================================================================================

SET NOCOUNT ON;
GO

DECLARE @Problems      NVARCHAR(4000) = N'',
        @MissingGrants NVARCHAR(1000);

IF (COL_LENGTH(N'vendor.TC_Energy_Gas_Day_Summary', N'IsLegacySignConvention') IS NULL
    OR COL_LENGTH(N'canada.NGTL_GP_MMCF', N'IsLegacySignConvention') IS NULL)
    BEGIN
        SET @Problems += N' IsLegacySignConvention is missing on the #16 or #23 table (run H1 and H4 first).';
    END

IF (OBJECT_ID(N'vendor.v_TC_Energy_Gas_Day_Summary', N'V') IS NULL
    OR OBJECT_ID(N'canada.V_NGTL_GP_MMCF', N'V') IS NULL)
    BEGIN
        SET @Problems += N' The #16 or #23 view is missing.';
    END

IF (DB_ID(N'TCEnergy') IS NULL
    OR OBJECT_ID(N'TCEnergy.arm.GdsrFieldSign', N'U') IS NULL
    OR OBJECT_ID(N'TCEnergy.arm.GdsrField', N'U') IS NULL)
    BEGIN
        SET @Problems += N' TCEnergy.arm.GdsrFieldSign / GdsrField is missing (run sql/TCEnergy/001).';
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
        RAISERROR(N'H7b refused, no view changed:%s', 16, 1, @Problems);
        SET NOEXEC ON;
    END
GO

-- -------------------------------------------------------------------------------------
-- Generate, verify, apply - one transaction.
-- -------------------------------------------------------------------------------------
SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @v             NVARCHAR(MAX),
        @JsonList      NVARCHAR(MAX),
        @HtmlList      NVARCHAR(MAX),
        @JsonNone      NVARCHAR(MAX),
        @HtmlNone      NVARCHAR(MAX),
        @MissingGrants NVARCHAR(1000),
        @Bad           NVARCHAR(2000),
        @Msg           NVARCHAR(2048),
        @Generated     NVARCHAR(30) = CONVERT(NVARCHAR(19), SYSUTCDATETIME(), 120) + N' UTC';

-- What the table says (read through dynamic SQL so a missing TCEnergy only fails the pre-check).
DECLARE @Gen TABLE
(
    Source           VARCHAR(4)   NOT NULL,
    Label            VARCHAR(150) NOT NULL,
    LegacySignFactor SMALLINT     NULL,
    SortOrder        SMALLINT     NOT NULL
);

-- The design's lists (§9.6): the generated ones must equal them exactly.
DECLARE @Exp TABLE (Source VARCHAR(4) NOT NULL, Label VARCHAR(150) NOT NULL);

INSERT INTO @Exp (Source, Label)
    VALUES ('Json', 'EmpressBorder'), ('Json', 'McneilBorder'), ('Json', 'AlbertaBorder'), ('Json', 'OtherBorders'),
           ('Json', 'Intraprovincial'), ('Json', 'TotalStorageIntraprovincial'), ('Json', 'TotalDeliveries'),
           ('Json', 'StorageDeliveries'), ('Json', 'GroundBirchEast'), ('Json', 'GordondaleBorder'), ('Json', 'NetStorage'),
           ('Json', 'TotalExportDeliveries'),
           ('Html', 'EMPRESS BORDER'), ('Html', 'MCNEILL BORDER'), ('Html', 'ALBERTA-B.C. BDR'), ('Html', '*OTHER BORDERS'),
           ('Html', 'Intraprovincial'), ('Html', 'Total Storage + Intraprovincial'), ('Html', 'Total NGTL Deliveries'),
           ('Html', 'Total Storage Deliveries'), ('Html', 'GROUNDBIRCH EAST'), ('Html', 'GORDONDALE BORDER'),
           ('Html', '**Total Net Storage'), ('Html', 'Total Storage Receipts');

BEGIN TRY
    INSERT INTO @Gen (Source, Label, LegacySignFactor, SortOrder)
        EXEC sp_executesql
            N'SELECT s.Source,
                     CASE WHEN s.Source = ''Json'' THEN f.MakoCategory ELSE f.GpMmcfLabel END,
                     s.LegacySignFactor,
                     f.SortOrder
                  FROM TCEnergy.arm.GdsrFieldSign AS s
                      JOIN TCEnergy.arm.GdsrField AS f
                          ON f.Field = s.Field
                  WHERE (s.Source = ''Json'' AND f.MakoCategory IS NOT NULL)
                     OR (s.Source = ''Html'' AND f.GpMmcfLabel IS NOT NULL);';

    SELECT @Bad = STRING_AGG(CONCAT(x.Side, N' ', x.Source, N' "', x.Label, N'"'), N'; ')
        FROM (
            SELECT N'generated-not-expected' AS Side, g.Source, g.Label
                FROM @Gen AS g
                WHERE g.LegacySignFactor = -1
                  AND NOT EXISTS (
                        SELECT 1
                            FROM @Exp AS e
                            WHERE e.Source = g.Source
                              AND e.Label COLLATE Latin1_General_BIN2 = g.Label
                      )
            UNION ALL
            SELECT N'expected-not-generated', e.Source, e.Label
                FROM @Exp AS e
                WHERE NOT EXISTS (
                        SELECT 1
                            FROM @Gen AS g
                            WHERE g.Source = e.Source
                              AND g.Label COLLATE Latin1_General_BIN2 = e.Label
                              AND g.LegacySignFactor = -1
                      )
        ) AS x;

    IF (@Bad IS NOT NULL)
        BEGIN
            SET @Msg = CONCAT(N'H7b refused: the flip lists generated from TCEnergy.arm.GdsrFieldSign differ from the design''s 12 + 12 (§9.6): ',
                              LEFT(@Bad, 1200), N'. Fix the seed (001) or the design first. No view changed.');
            THROW 51727, @Msg, 1;
        END

    SELECT @JsonList = STRING_AGG(CAST(N'''' + REPLACE(g.Label, N'''', N'''''') + N'''' AS NVARCHAR(MAX)), N', ') WITHIN GROUP (ORDER BY g.SortOrder)
        FROM @Gen AS g
        WHERE g.Source = 'Json'
          AND g.LegacySignFactor = -1;

    SELECT @HtmlList = STRING_AGG(CAST(N'''' + REPLACE(g.Label, N'''', N'''''') + N'''' AS NVARCHAR(MAX)), N', ') WITHIN GROUP (ORDER BY g.SortOrder)
        FROM @Gen AS g
        WHERE g.Source = 'Html'
          AND g.LegacySignFactor = -1;

    SELECT @JsonNone = STRING_AGG(CAST(g.Label AS NVARCHAR(MAX)), N', ') WITHIN GROUP (ORDER BY g.SortOrder)
        FROM @Gen AS g
        WHERE g.Source = 'Json'
          AND g.LegacySignFactor IS NULL;

    SELECT @HtmlNone = STRING_AGG(CAST(g.Label AS NVARCHAR(MAX)), N', ') WITHIN GROUP (ORDER BY g.SortOrder)
        FROM @Gen AS g
        WHERE g.Source = 'Html'
          AND g.LegacySignFactor IS NULL;

    BEGIN TRANSACTION;

    SET @v = N'CREATE OR ALTER VIEW vendor.v_TC_Energy_Gas_Day_Summary
AS
-- DLP 2026-12-16 (TCEnergy H7b, design T2, §3.3, §9.6): values are STORED as published; this view
-- shows them in the CURRENT sign convention. Gas days <= 2021-11-14 (IsLegacySignConvention = 1)
-- are negated for the categories whose JSON field flips at 2021-11-15 - the Json list of
-- TCEnergy.arm.GdsrFieldSign, generated ' + @Generated + N'. StorageReceipts is NOT on it (positive
-- in the JSON in both eras). NOT normalised, cannot be classified (TC11): ' + ISNULL(@JsonNone, N'(none)') + N'.
-- No vendor.API_Info_Log join (H7).
SELECT T.Id,
       T.ReportDate,
       T.[Group],
       T.Category,
       T.Value * CASE
                     WHEN T.IsLegacySignConvention = 1
                      AND T.Category IN (' + @JsonList + N') THEN -1
                     ELSE 1
                 END AS Value
    FROM vendor.TC_Energy_Gas_Day_Summary T;';
    EXEC (@v);

    SET @v = N'CREATE OR ALTER VIEW canada.V_NGTL_GP_MMCF
AS
-- DLP 2026-12-16 (TCEnergy H7b, design T2, §3.3, §9.6): values are STORED as published (the HTML
-- report''s convention; the table''s direct readers see them so); this view shows them in the
-- CURRENT sign convention. As-of <= 2021-11-15 (IsLegacySignConvention = 1) is negated for the
-- labels whose HTML row flips at gas day 2021-11-15 - the Html list of TCEnergy.arm.GdsrFieldSign,
-- generated ' + @Generated + N', which includes Total Storage Receipts. NOT normalised, cannot be
-- classified (TC11): ' + ISNULL(@HtmlNone, N'(none)') + N'.
-- No vendor.API_Info_Log join (H7).
SELECT N.Id,
       N.ReportDate,
       N.VolumeSummary,
       N.ProratedNOM * S.Factor AS ProratedNOM,
       N.ExtrapolatedVOL * S.Factor AS ExtrapolatedVOL,
       N.[800NOM] * S.Factor AS [800NOM]
    FROM canada.NGTL_GP_MMCF N
        CROSS APPLY (
            SELECT CASE
                       WHEN N.IsLegacySignConvention = 1
                        AND N.VolumeSummary IN (' + @HtmlList + N') THEN -1
                       ELSE 1
                   END AS Factor
        ) AS S;';
    EXEC (@v);

    -- Post-check 1: names, order and types unchanged.
    DECLARE @Expect TABLE (ViewName SYSNAME NOT NULL, Ord INT NOT NULL, ColumnName SYSNAME NOT NULL, TypeName SYSNAME NOT NULL);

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
               (N'canada.V_NGTL_GP_MMCF',              6, N'800NOM',          N'float');

    SET @Bad = NULL;

    SELECT @Bad = STRING_AGG(CONCAT(e.ViewName, N'#', e.Ord, N' ', e.ColumnName), N', ')
        FROM @Expect AS e
            LEFT JOIN sys.columns AS c
                ON  c.object_id = OBJECT_ID(e.ViewName)
                AND c.column_id = e.Ord
        WHERE c.column_id IS NULL
           OR c.name <> e.ColumnName
           OR TYPE_NAME(c.user_type_id) <> e.TypeName;

    IF (@Bad IS NOT NULL
        OR EXISTS (
                SELECT 1
                    FROM sys.columns AS c
                    WHERE (c.object_id = OBJECT_ID(N'vendor.v_TC_Energy_Gas_Day_Summary') AND c.column_id > 5)
                       OR (c.object_id = OBJECT_ID(N'canada.V_NGTL_GP_MMCF') AND c.column_id > 6)
            ))
        BEGIN
            SET @Msg = CONCAT(N'H7b post-check FAILED: a view column changed (', ISNULL(@Bad, N'extra columns'), N'). Rolled back.');
            THROW 51727, @Msg, 1;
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
            SET @Msg = CONCAT(N'H7b: GRANT POST-CHECK FAILED (', @MissingGrants, N'). Rolled back.');
            THROW 51729, @Msg, 1;
        END

    COMMIT TRANSACTION;

    PRINT CONCAT(N'H7b: #16 view normalises the Json list (', @JsonList, N'); #23 view normalises the Html list (', @HtmlList,
                 N'); WCSB dashboard grants intact.');
END TRY
BEGIN CATCH
    IF (XACT_STATE() <> 0)
        BEGIN
            ROLLBACK TRANSACTION;
        END

    SET @Msg = CONCAT(N'H7b FAILED (', ERROR_NUMBER(), N'): ', ERROR_MESSAGE(), N' No view changed.');
    RAISERROR(N'%s', 16, 1, @Msg);
END CATCH
GO

SET NOEXEC OFF;
GO
