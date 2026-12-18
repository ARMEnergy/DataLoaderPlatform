USE [Mako];
GO

-- =====================================================================================
-- SH2 - Mako: backfill the vintage columns of every legacy vendor.Operations_Forecast row
-- (SoCalGas design §9.2, §9.10 SH2; facts §13a items 2, 4, 7). SHARED: run once, by whichever
-- module cuts over first (marker DLP_OF_SH2).
--
-- WHERE IT RUNS    ARMH-OPSDB01 / Mako. 🔒 PROD write: owner / DBA only. In the quiet window,
--                  00:15-04:15 Central. It may span nights: every batch commits on its own and
--                  a re-run resumes from the lowest pending Id.
-- ORDER            SoCalGas / PGE §10 step 6: after SH1 (refuses without DLP_OF_SH1), before SH3
--                  (which refuses without DLP_OF_SH2).
-- WHAT IT CHANGES
--   Part 0  Read-only pre-checks: DLP_OF_SH1; ParamStyle set for sources 1-9; and the two §13a
--           item 4 assertions over every log row the table references - (a) the explicit-style
--           parse (101 / 23, ReportHour from " HH") equals the views' TRY_CAST under us_english
--           and is never NULL, (b) no table row lacks its log row - plus no log RecordDate is NULL.
--   Part 1  Resumable Id-range batches of @BatchRows (100,000), ONE transaction each, in Id order:
--           ReportDate, ReportHour (source 4 only), VintageAt (the log row's RecordDate, server-local
--           Central, AT TIME ZONE 'Central Standard Time', §13a item 2) and IsDLP = 0, for rows with
--           VintageAt IS NULL AND API_Log_Id IS NOT NULL. Stops starting batches after @MaxMinutes.
--           Rows the patched generic proc wrote since SH1 already carry the columns and are skipped;
--           merge-written rows (API_Log_Id NULL) are never touched.
--   Part 2  Only when nothing is pending: re-assert (a) on the table rows themselves (0 mismatches),
--           then ALTER INDEX PK_SoCalGas_DailyOperations REBUILD - OFFLINE on Standard Edition: it
--           blocks the legacy writer for its duration (§13 item 7, DBA timing pending) and removes
--           the page splits the wider rows caused. Grant post-check; marker DLP_OF_SH2. No
--           NOT NULL tightening follows (SC9).
-- REVERT  None needed: data only, in NULL-able columns no legacy reader uses. (By hand, the four
--         columns could be set back to NULL for API_Log_Id IS NOT NULL; there is no reason to.)
-- =====================================================================================

SET NOCOUNT ON;
SET LANGUAGE us_english;   -- the session language of the §13a item 4 verification
GO

-- -------------------------------------------------------------------------------------
-- Part 0. Pre-checks - READ-ONLY. Captures the grants for Part 2.
-- -------------------------------------------------------------------------------------
DROP TABLE IF EXISTS #DLP_GrantsBefore;

CREATE TABLE #DLP_GrantsBefore
(
    Class          TINYINT       NOT NULL,
    MajorId        INT           NOT NULL,
    MinorId        INT           NOT NULL,
    GranteeId      INT           NOT NULL,
    PermissionName NVARCHAR(128) COLLATE DATABASE_DEFAULT NOT NULL,
    State          CHAR(1)       COLLATE DATABASE_DEFAULT NOT NULL
);

INSERT INTO #DLP_GrantsBefore (Class, MajorId, MinorId, GranteeId, PermissionName, State)
    SELECT p.class, p.major_id, p.minor_id, p.grantee_principal_id, p.permission_name, p.state
        FROM sys.database_permissions AS p
        WHERE (p.class = 3 AND p.major_id = SCHEMA_ID(N'vendor'))
           OR (p.class = 1 AND p.major_id = OBJECT_ID(N'vendor.Operations_Forecast'));

DECLARE @Problems NVARCHAR(4000) = N'',
        @n        BIGINT;

IF (NOT EXISTS (
        SELECT 1
            FROM sys.extended_properties AS ep
            WHERE ep.class = 1
              AND ep.major_id = OBJECT_ID(N'vendor.Operations_Forecast')
              AND ep.minor_id = 0
              AND ep.name = N'DLP_OF_SH1'
    ))
    BEGIN
        SET @Problems += N' SH1 has not run (no marker DLP_OF_SH1).';
    END

IF (@Problems = N'')
    BEGIN
        EXEC sp_executesql
            N'SELECT @out = COUNT(*)
                  FROM vendor.Operations_Forecast_Source AS s
                  WHERE s.Id BETWEEN 1 AND 9
                    AND (s.ParamStyle IS NULL OR s.ParamStyle NOT IN (23, 101) OR s.ParamHasHour IS NULL);',
            N'@out BIGINT OUTPUT',
            @out = @n OUTPUT;

        IF (@n > 0)
            BEGIN
                SET @Problems += N' ParamStyle / ParamHasHour is missing on a source 1-9 (re-run SH1).';
            END

        -- (b) every table row has its log row.
        SELECT @n = COUNT_BIG(*)
            FROM vendor.Operations_Forecast AS d
            WHERE d.API_Log_Id IS NOT NULL
              AND NOT EXISTS (
                    SELECT 1
                        FROM vendor.API_Info_Log AS l
                        WHERE l.Id = d.API_Log_Id
                  );

        IF (@n > 0)
            BEGIN
                SET @Problems += CONCAT(N' ', @n, N' row(s) reference a missing vendor.API_Info_Log row (0 on 2026-12-16).');
            END

        -- (a) explicit-style parse = the views' TRY_CAST, never NULL; RecordDate present.
        EXEC sp_executesql
            N'SELECT @out = COUNT(*)
                  FROM (
                      SELECT DISTINCT d.API_Log_Id, d.SourceId
                          FROM vendor.Operations_Forecast AS d
                          WHERE d.API_Log_Id IS NOT NULL
                            AND d.VintageAt IS NULL
                  ) AS d
                      JOIN vendor.API_Info_Log AS l
                          ON l.Id = d.API_Log_Id
                      JOIN vendor.Operations_Forecast_Source AS s
                          ON s.Id = d.SourceId
                      CROSS APPLY (
                          SELECT CASE s.ParamStyle
                                     WHEN 101 THEN TRY_CONVERT(DATE, LEFT(l.API_Param, 10), 101)
                                     WHEN 23 THEN TRY_CONVERT(DATE, LEFT(l.API_Param, 10), 23)
                                 END AS NewDate,
                                 CASE
                                     WHEN l.API_Param LIKE ''% %'' THEN TRY_CAST(LEFT(l.API_Param, CHARINDEX('' '', l.API_Param)) AS DATE)
                                     ELSE TRY_CAST(l.API_Param AS DATE)
                                 END AS OldDate,
                                 CASE
                                     WHEN s.ParamHasHour = 1 THEN TRY_CAST(RIGHT(l.API_Param, LEN(l.API_Param) - CHARINDEX('' '', l.API_Param)) AS INT)
                                 END AS NewHour,
                                 CASE
                                     WHEN l.API_Param LIKE ''% %'' THEN TRY_CAST(RIGHT(l.API_Param, LEN(l.API_Param) - CHARINDEX('' '', l.API_Param)) AS INT)
                                 END AS OldHour
                      ) AS p
                  WHERE p.NewDate IS NULL
                     OR p.OldDate IS NULL
                     OR p.NewDate <> p.OldDate
                     OR ISNULL(p.NewHour, -1) <> ISNULL(p.OldHour, -1)
                     OR (s.ParamHasHour = 1 AND p.NewHour IS NULL)
                     OR l.RecordDate IS NULL;',
            N'@out BIGINT OUTPUT',
            @out = @n OUTPUT;

        IF (@n > 0)
            BEGIN
                SET @Problems += CONCAT(N' ', @n, N' (log row, source) pair(s) parse differently from the views'' TRY_CAST, to NULL, or have no RecordDate (0 on 2026-12-16).');
            END
    END

IF (@Problems <> N'')
    BEGIN
        RAISERROR(N'SH2 refused, nothing changed:%s', 16, 1, @Problems);
        SET NOEXEC ON;
    END
ELSE
    BEGIN
        PRINT N'SH2: pre-checks passed.';
    END
GO

-- -------------------------------------------------------------------------------------
-- Part 1. Resumable batches. Change @MaxMinutes to fit the night's window.
-- -------------------------------------------------------------------------------------
SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @BatchRows  INT          = 100000,
        @MaxMinutes INT          = 200,       -- 00:15 + 200 min = 03:35, leaving time for Part 2
        @Started    DATETIME2(3) = SYSUTCDATETIME(),
        @Last       INT,
        @Hi         INT,
        @MaxId      INT,
        @Rows       INT,
        @Total      BIGINT       = 0,
        @Batches    INT          = 0,
        @Msg        NVARCHAR(2048);

SELECT @Last = MIN(d.Id) - 1
    FROM vendor.Operations_Forecast AS d
    WHERE d.VintageAt IS NULL
      AND d.API_Log_Id IS NOT NULL;

SELECT @MaxId = MAX(d.Id)
    FROM vendor.Operations_Forecast AS d;

BEGIN TRY
    WHILE (@Last IS NOT NULL AND @Last < @MaxId AND DATEDIFF(MINUTE, @Started, SYSUTCDATETIME()) < @MaxMinutes)
        BEGIN
            SET @Hi = @Last + @BatchRows;

            BEGIN TRANSACTION;

            UPDATE d
                SET d.ReportDate = CASE s.ParamStyle
                                       WHEN 101 THEN TRY_CONVERT(DATE, LEFT(l.API_Param, 10), 101)
                                       WHEN 23 THEN TRY_CONVERT(DATE, LEFT(l.API_Param, 10), 23)
                                   END,
                    d.ReportHour = CASE
                                       WHEN s.ParamHasHour = 1 THEN TRY_CAST(RIGHT(l.API_Param, LEN(l.API_Param) - CHARINDEX(' ', l.API_Param)) AS TINYINT)
                                   END,
                    d.VintageAt = CONVERT(DATETIMEOFFSET(0), l.RecordDate AT TIME ZONE 'Central Standard Time'),
                    d.IsDLP = 0
                FROM vendor.Operations_Forecast AS d
                    JOIN vendor.API_Info_Log AS l
                        ON l.Id = d.API_Log_Id
                    JOIN vendor.Operations_Forecast_Source AS s
                        ON s.Id = d.SourceId
                WHERE d.Id > @Last
                  AND d.Id <= @Hi
                  AND d.VintageAt IS NULL
                  AND d.API_Log_Id IS NOT NULL;

            SET @Rows = @@ROWCOUNT;

            COMMIT TRANSACTION;

            SET @Total += @Rows;
            SET @Batches += 1;
            SET @Last = @Hi;
        END
END TRY
BEGIN CATCH
    IF (XACT_STATE() <> 0)
        BEGIN
            ROLLBACK TRANSACTION;
        END

    SET @Msg = CONCAT(N'SH2 part 1 FAILED in the batch after Id ', @Last, N' (', ERROR_NUMBER(), N'): ', ERROR_MESSAGE(),
                      N' Earlier batches are committed; fix and re-run to resume.');
    RAISERROR(N'%s', 16, 1, @Msg);
    SET NOEXEC ON;
END CATCH

PRINT CONCAT(N'SH2 part 1: ', @Total, N' row(s) backfilled in ', @Batches, N' batch(es), up to Id ', ISNULL(@Last, @MaxId), N' of ', @MaxId, N'.');
GO

-- -------------------------------------------------------------------------------------
-- Part 2. Only when nothing is pending: re-assert, rebuild, post-check, mark.
-- -------------------------------------------------------------------------------------
SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @Pending       BIGINT,
        @Mismatch      BIGINT,
        @MissingGrants NVARCHAR(2000),
        @Marker        SQL_VARIANT,
        @Msg           NVARCHAR(2048);

SELECT @Pending = COUNT_BIG(*)
    FROM vendor.Operations_Forecast AS d
    WHERE d.VintageAt IS NULL
      AND d.API_Log_Id IS NOT NULL;

IF (@Pending > 0)
    BEGIN
        PRINT CONCAT(N'SH2: ', @Pending, N' row(s) still pending. Re-run SH2 in the next quiet window; the PK rebuild and the marker wait for it.');
        SET NOEXEC ON;
    END
GO

SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @Mismatch      BIGINT,
        @MissingGrants NVARCHAR(2000),
        @Marker        SQL_VARIANT,
        @Msg           NVARCHAR(2048);

-- (a) again, now on the table rows themselves.
SELECT @Mismatch = COUNT_BIG(*)
    FROM vendor.Operations_Forecast AS d
        JOIN vendor.API_Info_Log AS l
            ON l.Id = d.API_Log_Id
    WHERE d.ReportDate IS NULL
       OR d.ReportDate <> CASE
                              WHEN l.API_Param LIKE '% %' THEN TRY_CAST(LEFT(l.API_Param, CHARINDEX(' ', l.API_Param)) AS DATE)
                              ELSE TRY_CAST(l.API_Param AS DATE)
                          END
       OR ISNULL(CAST(d.ReportHour AS INT), -1) <> ISNULL(CASE
                                                              WHEN l.API_Param LIKE '% %'
                                                              THEN TRY_CAST(RIGHT(l.API_Param, LEN(l.API_Param) - CHARINDEX(' ', l.API_Param)) AS INT)
                                                          END, -1)
       OR d.IsDLP IS NULL
       OR d.IsDLP <> 0;

IF (@Mismatch > 0)
    BEGIN
        SET @Msg = CONCAT(N'SH2 part 2 refused: ', @Mismatch, N' legacy row(s) whose ReportDate / ReportHour differ from the views'' parse, or whose IsDLP is not 0. No rebuild, no marker; inspect.');
        RAISERROR(N'%s', 16, 1, @Msg);
        SET NOEXEC ON;
    END
GO

-- Offline on Standard Edition: blocks the legacy writer while it runs (quiet window only). The
-- rebuild is its own batch, so a failure here (a lock timeout, log space, a kill) would otherwise
-- let the next batch set DLP_OF_SH2 over an unrebuilt PK: a failed rebuild sets NOEXEC ON, and
-- the NOEXEC OFF at the end of the script restores the session.
DECLARE @RebuildMsg NVARCHAR(2048);

BEGIN TRY
    ALTER INDEX PK_SoCalGas_DailyOperations ON vendor.Operations_Forecast REBUILD;
END TRY
BEGIN CATCH
    IF (XACT_STATE() <> 0)
        BEGIN
            ROLLBACK TRANSACTION;
        END

    SET @RebuildMsg = CONCAT(N'SH2 part 2: the PK rebuild FAILED (', ERROR_NUMBER(), N'): ', ERROR_MESSAGE(),
                             N' No marker set; the backfill is complete, so a re-run in the next quiet window only rebuilds.');
    RAISERROR(N'%s', 16, 1, @RebuildMsg);
    SET NOEXEC ON;
END CATCH
GO

SET NOCOUNT ON;

DECLARE @MissingGrants NVARCHAR(2000),
        @Marker        SQL_VARIANT,
        @Msg           NVARCHAR(2048);

SELECT @MissingGrants = STRING_AGG(CONCAT(g.PermissionName, N' class ', g.Class, N' on ', ISNULL(OBJECT_NAME(g.MajorId), SCHEMA_NAME(g.MajorId)),
                                          N' to ', USER_NAME(g.GranteeId)), N'; ')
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
        SET @Msg = CONCAT(N'SH2 GRANT POST-CHECK FAILED (', LEFT(@MissingGrants, 1500), N'). Restore the grants; no marker set.');
        THROW 51749, @Msg, 1;
    END

SET @Marker = CONVERT(NVARCHAR(100), CONCAT(N'SH2 complete ', CONVERT(NVARCHAR(30), SYSUTCDATETIME(), 126), N' UTC'));

IF (EXISTS (
        SELECT 1
            FROM sys.extended_properties AS ep
            WHERE ep.class = 1
              AND ep.major_id = OBJECT_ID(N'vendor.Operations_Forecast')
              AND ep.minor_id = 0
              AND ep.name = N'DLP_OF_SH2'
    ))
    BEGIN
        EXEC sp_updateextendedproperty @name = N'DLP_OF_SH2', @value = @Marker,
             @level0type = N'SCHEMA', @level0name = N'vendor', @level1type = N'TABLE', @level1name = N'Operations_Forecast';
    END
ELSE
    BEGIN
        EXEC sp_addextendedproperty @name = N'DLP_OF_SH2', @value = @Marker,
             @level0type = N'SCHEMA', @level0name = N'vendor', @level1type = N'TABLE', @level1name = N'Operations_Forecast';
    END

PRINT N'SH2 done: every legacy row carries ReportDate / VintageAt / IsDLP = 0, the PK is rebuilt, grants intact, marker DLP_OF_SH2 set. Next: SH3.';
GO

SET NOEXEC OFF;
GO
