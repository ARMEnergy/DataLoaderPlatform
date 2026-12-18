USE [Mako];
GO

-- =====================================================================================
-- PG-H1 - Mako: PG&E legacy corrections (PGE design §9.6 PG-H1, PG7, decision C; facts §13a
-- items 7, 9)
--
-- WHERE IT RUNS    ARMH-OPSDB01 / Mako (part 2 reads PGE.arm read-only). 🔒 PROD write: owner /
--                  DBA only. Away from the legacy PG&E tick (10:05 CT).
-- ORDER (§10)      Step 7, after the shared SH1-SH3 (refuses without DLP_OF_SH1: the column must
--                  already be FLOAT, or ROUND would be stored back as real) and after sql/PGE
--                  001-004 (step 2): PG-H1 -> PG-H2. Re-run it once right after the switch (step 8)
--                  to round the legacy's last temperature rows; it only touches rows not yet rounded.
-- WHAT IT CHANGES
--   Part 1  Decision C, ARCHIVE FIRST, one statement: the COMPOSITE TEMPERATURE rows of sources 3
--           ("PG&E Supply & Demand"), 8 (Forecast) and 9 (Actual) whose value is not already its
--           one-decimal rounding are set to ROUND(OperationValue, 1); UPDATE ... OUTPUT deleted.*
--           writes each original into vendor.Operations_Forecast_Archive (ArchivedReason
--           'REAL_ROUNDING') in the same statement. Merge-written rows (IsDLP = 1) are never
--           touched. REFUSES unless every candidate is within 1e-4 of its rounding (all 5,297 rows
--           were within 3.1e-6 on 2026-12-16; temperature is the only fractional PG&E row).
--           Reports the count; sets marker DLP_OF_PG_H1.
--   Part 2  READ-ONLY assertion: every Mako name the PGE seed emits resolves in the lookups - the
--           four source names, every PgeRow MakoGroup / MakoOperation, and the categories
--           'Actual' and 'Forecast' (§9.4: the merge never inserts a lookup). Lists the missing
--           and THROWs 51745.
-- REVERT  Data: restore the originals from the archive -
--           UPDATE t SET t.OperationValue = a.OperationValue
--               FROM vendor.Operations_Forecast AS t
--                   JOIN vendor.Operations_Forecast_Archive AS a
--                       ON a.Id = t.Id AND a.ArchivedReason = 'REAL_ROUNDING';
--         No view or proc is changed, so there is no _Revert script.
-- =====================================================================================

SET NOCOUNT ON;
GO

DECLARE @Problems NVARCHAR(4000) = N'';

IF (NOT EXISTS (
        SELECT 1
            FROM sys.extended_properties AS ep
            WHERE ep.class = 1
              AND ep.major_id = OBJECT_ID(N'vendor.Operations_Forecast')
              AND ep.minor_id = 0
              AND ep.name = N'DLP_OF_SH1'
    )
    OR OBJECT_ID(N'vendor.Operations_Forecast_Archive', N'U') IS NULL
    OR EXISTS (
            SELECT 1
                FROM sys.columns AS c
                WHERE c.object_id = OBJECT_ID(N'vendor.Operations_Forecast')
                  AND c.name = N'OperationValue'
                  AND TYPE_NAME(c.user_type_id) <> N'float'
        ))
    BEGIN
        SET @Problems += N' SH1 has not run (no DLP_OF_SH1, no archive, or OperationValue is not FLOAT).';
    END

IF ((
        SELECT COUNT(*)
            FROM vendor.Operations_Forecast_Source
            WHERE Name IN ('PG&E Supply & Demand', 'PG&E Supply & Demand Forecast', 'PG&E Supply & Demand Actual')
    ) <> 3
    OR NOT EXISTS (
            SELECT 1
                FROM vendor.Operations_Forecast_Operation
                WHERE Name = 'COMPOSITE TEMPERATURE'
        ))
    BEGIN
        SET @Problems += N' The three PG&E supply & demand sources or the COMPOSITE TEMPERATURE operation do not resolve.';
    END

IF (@Problems <> N'')
    BEGIN
        RAISERROR(N'PG-H1 refused, nothing changed:%s', 16, 1, @Problems);
        SET NOEXEC ON;
    END
GO

-- -------------------------------------------------------------------------------------
-- Part 1. Archive and round, one statement, one transaction with the guard and the post-check.
-- -------------------------------------------------------------------------------------
SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @Op            SMALLINT,
        @Candidates    INT,
        @OutOfTol      INT,
        @Rounded       INT,
        @Left          INT,
        @MissingGrants NVARCHAR(2000),
        @Marker        SQL_VARIANT,
        @Msg           NVARCHAR(2048);

DECLARE @Sources TABLE (SourceId SMALLINT NOT NULL PRIMARY KEY);

INSERT INTO @Sources (SourceId)
    SELECT s.Id
        FROM vendor.Operations_Forecast_Source AS s
        WHERE s.Name IN ('PG&E Supply & Demand', 'PG&E Supply & Demand Forecast', 'PG&E Supply & Demand Actual');

SELECT @Op = o.Id
    FROM vendor.Operations_Forecast_Operation AS o
    WHERE o.Name = 'COMPOSITE TEMPERATURE';

DROP TABLE IF EXISTS #DLP_GrantsBefore;

SELECT p.class AS Class, p.major_id AS MajorId, p.minor_id AS MinorId, p.grantee_principal_id AS GranteeId,
       CAST(p.permission_name AS NVARCHAR(128)) COLLATE DATABASE_DEFAULT AS PermissionName,
       CAST(p.state AS CHAR(1)) COLLATE DATABASE_DEFAULT AS State
    INTO #DLP_GrantsBefore
    FROM sys.database_permissions AS p
    WHERE p.class = 3
      AND p.major_id = SCHEMA_ID(N'vendor');

BEGIN TRY
    BEGIN TRANSACTION;

    SELECT @Candidates = COUNT(*),
           @OutOfTol = ISNULL(SUM(CASE WHEN ABS(t.OperationValue - ROUND(t.OperationValue, 1)) > 1E-4 THEN 1 ELSE 0 END), 0)
        FROM vendor.Operations_Forecast AS t WITH (UPDLOCK, HOLDLOCK)
        WHERE t.SourceId IN (
                SELECT s.SourceId
                    FROM @Sources AS s
              )
          AND t.OperationId = @Op
          AND ISNULL(t.IsDLP, 0) = 0
          AND t.OperationValue <> ROUND(t.OperationValue, 1);

    IF (@OutOfTol > 0)
        BEGIN
            SET @Msg = CONCAT(N'PG-H1 part 1 refused: ', @OutOfTol, N' of ', @Candidates,
                              N' COMPOSITE TEMPERATURE row(s) are more than 1e-4 from their one-decimal rounding (none were on 2026-12-16). Nothing changed.');
            THROW 51745, @Msg, 1;
        END

    UPDATE t
        SET t.OperationValue = ROUND(t.OperationValue, 1)
        OUTPUT deleted.Id, deleted.API_Log_Id, deleted.SourceId, deleted.GroupId, deleted.SubgroupId, deleted.CategoryId,
               deleted.CategoryDate, deleted.OperationId, deleted.OperationValue, deleted.ReportDate, deleted.ReportHour,
               deleted.VintageAt, deleted.dlp_last_update, deleted.update_timestamp, deleted.IsDLP,
               SYSUTCDATETIME(), 'REAL_ROUNDING'
            INTO vendor.Operations_Forecast_Archive
            (
                Id, API_Log_Id, SourceId, GroupId, SubgroupId, CategoryId, CategoryDate, OperationId, OperationValue,
                ReportDate, ReportHour, VintageAt, dlp_last_update, update_timestamp, IsDLP, ArchivedAtUtc, ArchivedReason
            )
        FROM vendor.Operations_Forecast AS t
        WHERE t.SourceId IN (
                SELECT s.SourceId
                    FROM @Sources AS s
              )
          AND t.OperationId = @Op
          AND ISNULL(t.IsDLP, 0) = 0
          AND t.OperationValue <> ROUND(t.OperationValue, 1);

    SET @Rounded = @@ROWCOUNT;

    SELECT @Left = COUNT(*)
        FROM vendor.Operations_Forecast AS t
        WHERE t.SourceId IN (
                SELECT s.SourceId
                    FROM @Sources AS s
              )
          AND t.OperationId = @Op
          AND ISNULL(t.IsDLP, 0) = 0
          AND t.OperationValue <> ROUND(t.OperationValue, 1);

    IF (@Rounded <> @Candidates OR @Left <> 0)
        BEGIN
            SET @Msg = CONCAT(N'PG-H1 part 1: rounded ', @Rounded, N' of ', @Candidates, N' candidate(s), ', @Left, N' left. Rolling back.');
            THROW 51745, @Msg, 1;
        END

    SELECT @MissingGrants = STRING_AGG(CONCAT(g.PermissionName, N' on schema ', SCHEMA_NAME(g.MajorId), N' to ', USER_NAME(g.GranteeId)), N'; ')
        FROM #DLP_GrantsBefore AS g
        WHERE NOT EXISTS (
                SELECT 1
                    FROM sys.database_permissions AS p
                    WHERE p.class = g.Class
                      AND p.major_id = g.MajorId
                      AND p.minor_id = g.MinorId
                      AND p.grantee_principal_id = g.GranteeId
                      AND p.permission_name COLLATE DATABASE_DEFAULT = g.PermissionName
                      AND p.state COLLATE DATABASE_DEFAULT = g.State
              );

    IF (@MissingGrants IS NOT NULL)
        BEGIN
            SET @Msg = CONCAT(N'PG-H1 GRANT POST-CHECK FAILED (', LEFT(@MissingGrants, 1500), N'). Rolling back.');
            THROW 51749, @Msg, 1;
        END

    SET @Marker = CONVERT(NVARCHAR(100), CONCAT(N'PG-H1 rounded ', @Rounded, N' rows ', CONVERT(NVARCHAR(30), SYSUTCDATETIME(), 126), N' UTC'));

    IF (EXISTS (
            SELECT 1
                FROM sys.extended_properties AS ep
                WHERE ep.class = 1
                  AND ep.major_id = OBJECT_ID(N'vendor.Operations_Forecast')
                  AND ep.minor_id = 0
                  AND ep.name = N'DLP_OF_PG_H1'
        ))
        BEGIN
            EXEC sp_updateextendedproperty @name = N'DLP_OF_PG_H1', @value = @Marker,
                 @level0type = N'SCHEMA', @level0name = N'vendor', @level1type = N'TABLE', @level1name = N'Operations_Forecast';
        END
    ELSE
        BEGIN
            EXEC sp_addextendedproperty @name = N'DLP_OF_PG_H1', @value = @Marker,
                 @level0type = N'SCHEMA', @level0name = N'vendor', @level1type = N'TABLE', @level1name = N'Operations_Forecast';
        END

    COMMIT TRANSACTION;

    PRINT CONCAT(N'PG-H1 part 1: ', @Rounded, N' COMPOSITE TEMPERATURE row(s) archived (REAL_ROUNDING) and rounded to one decimal.');
END TRY
BEGIN CATCH
    IF (XACT_STATE() <> 0)
        BEGIN
            ROLLBACK TRANSACTION;
        END

    SET @Msg = CONCAT(N'PG-H1 part 1 FAILED (', ERROR_NUMBER(), N'): ', ERROR_MESSAGE(), N' Nothing was changed.');
    RAISERROR(N'%s', 16, 1, @Msg);
    SET NOEXEC ON;
END CATCH
GO

-- -------------------------------------------------------------------------------------
-- Part 2. Every PGE seed name resolves in the Mako lookups (read-only).
-- -------------------------------------------------------------------------------------
SET NOCOUNT ON;

DECLARE @Missing NVARCHAR(MAX),
        @Msg     NVARCHAR(2048);

IF (DB_ID(N'PGE') IS NULL)
    BEGIN
        THROW 51745, N'PG-H1 part 2: database PGE does not exist (deploy sql/PGE 001-004 first, step 2). Part 1 is in place.', 1;
    END

EXEC sp_executesql
    N'SELECT @out = STRING_AGG(CAST(CONCAT(n.Kind, N'': '', n.Name) AS NVARCHAR(MAX)), N''; '')
          FROM (
              SELECT ''Source'' AS Kind, s.Name
                  FROM (
                      VALUES (CAST(''PG&E Storage Activity Forecast'' AS VARCHAR(150))),
                             (CAST(''PG&E Storage Activity Actual'' AS VARCHAR(150))),
                             (CAST(''PG&E Supply & Demand Forecast'' AS VARCHAR(150))),
                             (CAST(''PG&E Supply & Demand Actual'' AS VARCHAR(150)))
                  ) AS s (Name)
                  WHERE NOT EXISTS (
                          SELECT 1
                              FROM vendor.Operations_Forecast_Source AS x
                              WHERE x.Name = s.Name
                        )
              UNION
              SELECT ''Category'', c.Name
                  FROM (
                      VALUES (CAST(''Actual'' AS VARCHAR(150))),
                             (CAST(''Forecast'' AS VARCHAR(150)))
                  ) AS c (Name)
                  WHERE NOT EXISTS (
                          SELECT 1
                              FROM vendor.Operations_Forecast_Category AS x
                              WHERE x.Name = c.Name
                        )
              UNION
              SELECT ''Group'', g.Name
                  FROM (
                      SELECT DISTINCT r.MakoGroup AS Name
                          FROM PGE.arm.PgeRow AS r
                          WHERE r.MakoGroup IS NOT NULL
                  ) AS g
                  WHERE NOT EXISTS (
                          SELECT 1
                              FROM vendor.Operations_Forecast_Group AS x
                              WHERE x.Name = g.Name
                        )
              UNION
              SELECT ''Operation'', o.Name
                  FROM (
                      SELECT DISTINCT r.MakoOperation AS Name
                          FROM PGE.arm.PgeRow AS r
                          WHERE r.MakoOperation IS NOT NULL
                  ) AS o
                  WHERE NOT EXISTS (
                          SELECT 1
                              FROM vendor.Operations_Forecast_Operation AS x
                              WHERE x.Name = o.Name
                        )
          ) AS n;',
    N'@out NVARCHAR(MAX) OUTPUT',
    @out = @Missing OUTPUT;

IF (@Missing IS NOT NULL)
    BEGIN
        SET @Msg = CONCAT(N'PG-H1 part 2: PGE seed name(s) missing from the Mako lookups - add them with an owner seed hotfix (the merge never inserts a lookup): ',
                          LEFT(@Missing, 1700));
        THROW 51745, @Msg, 1;
    END

PRINT N'PG-H1 done: temperatures rounded (archived first); every PGE seed name resolves in the Mako lookups. Next: PG-H2.';
GO

SET NOEXEC OFF;
GO
