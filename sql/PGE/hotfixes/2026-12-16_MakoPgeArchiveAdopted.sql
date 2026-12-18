USE [Mako];
GO

-- =====================================================================================
-- PG-H3 - Mako: archive every legacy row of sources 7 and 9 before DLP.merge_pge adopts them
-- (PGE design §9.1, §9.5, §9.6 PG-H3, X4; shared contract SoCalGas §9.6; facts SoCalGas §13a item 4)
--
-- WHERE IT RUNS    ARMH-OPSDB01 / Mako. 🔒 PROD write: owner only.
-- ORDER (§10)      Step 8, the switch (a weekday after 16:00 CT):
--                    1. vendor.API_Info 8, 9, 10, 11 -> IsActive = 0;
--                    2. THIS script;
--                    3. re-run PG-H1 (rounds the legacy's last temperature rows);
--                    4. enable the step (core.AdditionalProcesses.Enabled = 1 for
--                       'Mako.DLP.merge_pge'); catch-up EXEC Mako.DLP.merge_pge @MaxSeconds = 1800;
--                       until it prints "caught up".
-- WHAT IT CHANGES  ONE transaction: copies every row of sources 7 ("PG&E Storage Activity Actual")
--                  and 9 ("PG&E Supply & Demand Actual") - the ADOPTED PG&E sources; 6 and 8 are
--                  live-only and never touched - into vendor.Operations_Forecast_Archive with
--                  ArchivedReason 'ADOPTED_BY_DLP', Ids kept (source-9 temperatures appear a second
--                  time, after their PG-H1 'REAL_ROUNDING' copy). This includes the legacy
--                  Balancing Gas / PG&E Total Gas in Storage rows the mirror removes (PG4).
--                  Verifies the copy count, re-checks the grants, sets marker DLP_OF_PG_H3.
-- GUARDS           Refuses, changing nothing, unless: SH1 ran (the archive exists); API_Info 8-11
--                  are inactive; NO row of 7 or 9 is merge-written yet (IsDLP = 1 - archive first);
--                  sources 7 / 9 hold >= 20,400 / 44,764 rows (§13a item 4). A re-run after success
--                  finds the marker and skips.
-- REVERT           None needed: the archive is additive. To restore after a rollback (§9.7),
--                  re-insert from the archive WHERE ArchivedReason = 'ADOPTED_BY_DLP' (SET
--                  IDENTITY_INSERT vendor.Operations_Forecast ON keeps the Ids) after deleting the
--                  merge-written rows of sources 7 and 9.
-- =====================================================================================

SET NOCOUNT ON;
GO

IF (EXISTS (
        SELECT 1
            FROM sys.extended_properties AS ep
            WHERE ep.class = 1
              AND ep.major_id = OBJECT_ID(N'vendor.Operations_Forecast')
              AND ep.minor_id = 0
              AND ep.name = N'DLP_OF_PG_H3'
    ))
    BEGIN
        PRINT N'PG-H3: already done (marker DLP_OF_PG_H3); nothing to do.';
        SET NOEXEC ON;
    END
GO

DECLARE @Problems NVARCHAR(4000) = N'',
        @Bad      NVARCHAR(1000),
        @S7       SMALLINT,
        @S9       SMALLINT,
        @n7       BIGINT,
        @n9       BIGINT;

IF (NOT EXISTS (
        SELECT 1
            FROM sys.extended_properties AS ep
            WHERE ep.class = 1
              AND ep.major_id = OBJECT_ID(N'vendor.Operations_Forecast')
              AND ep.minor_id = 0
              AND ep.name = N'DLP_OF_SH1'
    )
    OR OBJECT_ID(N'vendor.Operations_Forecast_Archive', N'U') IS NULL)
    BEGIN
        SET @Problems += N' SH1 has not run (no DLP_OF_SH1 marker or no vendor.Operations_Forecast_Archive).';
    END

SELECT @Bad = STRING_AGG(CONCAT(a.Id, N' ', a.Name), N'; ')
    FROM vendor.API_Info AS a
    WHERE a.Name IN ('PG&E Storage Activity Actual', 'PG&E Storage Activity Forecast', 'PG&E Supply & Demand Actual', 'PG&E Supply & Demand Forecast')
      AND a.IsActive = 1;

IF (@Bad IS NOT NULL)
    BEGIN
        SET @Problems += CONCAT(N' Legacy API rows still active (set IsActive = 0 first, §10 step 8): ', @Bad, N'.');
    END

SELECT @S7 = MAX(CASE WHEN s.Name = 'PG&E Storage Activity Actual' THEN s.Id END),
       @S9 = MAX(CASE WHEN s.Name = 'PG&E Supply & Demand Actual' THEN s.Id END)
    FROM vendor.Operations_Forecast_Source AS s
    WHERE s.Name IN ('PG&E Storage Activity Actual', 'PG&E Supply & Demand Actual');

IF (@S7 IS NULL OR @S9 IS NULL)
    BEGIN
        SET @Problems += N' The PG&E actual source names do not resolve.';
    END
ELSE
    BEGIN
        IF (EXISTS (
                SELECT 1
                    FROM vendor.Operations_Forecast AS t
                    WHERE t.SourceId IN (@S7, @S9)
                      AND t.IsDLP = 1
            ))
            BEGIN
                SET @Problems += N' Sources 7/9 already hold merge-written rows (IsDLP = 1): the merge ran before the archive. Disable the step and inspect.';
            END

        SELECT @n7 = SUM(CASE WHEN t.SourceId = @S7 THEN 1 ELSE 0 END),
               @n9 = SUM(CASE WHEN t.SourceId = @S9 THEN 1 ELSE 0 END)
            FROM vendor.Operations_Forecast AS t
            WHERE t.SourceId IN (@S7, @S9);

        IF (ISNULL(@n7, 0) < 20400 OR ISNULL(@n9, 0) < 44764)
            BEGIN
                SET @Problems += CONCAT(N' Sources 7 / 9 hold ', ISNULL(@n7, 0), N' / ', ISNULL(@n9, 0), N' row(s), fewer than the 20,400 / 44,764 of 2026-12-16.');
            END
    END

IF (@Problems <> N'')
    BEGIN
        RAISERROR(N'PG-H3 refused, nothing changed:%s', 16, 1, @Problems);
        SET NOEXEC ON;
    END
GO

SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @S7            SMALLINT,
        @S9            SMALLINT,
        @Rows          BIGINT,
        @Copied        BIGINT,
        @MissingGrants NVARCHAR(2000),
        @Marker        SQL_VARIANT,
        @Msg           NVARCHAR(2048);

DROP TABLE IF EXISTS #DLP_GrantsBefore;

SELECT p.class AS Class, p.major_id AS MajorId, p.minor_id AS MinorId, p.grantee_principal_id AS GranteeId,
       CAST(p.permission_name AS NVARCHAR(128)) COLLATE DATABASE_DEFAULT AS PermissionName,
       CAST(p.state AS CHAR(1)) COLLATE DATABASE_DEFAULT AS State
    INTO #DLP_GrantsBefore
    FROM sys.database_permissions AS p
    WHERE p.class = 3
      AND p.major_id = SCHEMA_ID(N'vendor');

SELECT @S7 = MAX(CASE WHEN s.Name = 'PG&E Storage Activity Actual' THEN s.Id END),
       @S9 = MAX(CASE WHEN s.Name = 'PG&E Supply & Demand Actual' THEN s.Id END)
    FROM vendor.Operations_Forecast_Source AS s
    WHERE s.Name IN ('PG&E Storage Activity Actual', 'PG&E Supply & Demand Actual');

BEGIN TRY
    BEGIN TRANSACTION;

    SELECT @Rows = COUNT_BIG(*)
        FROM vendor.Operations_Forecast AS t WITH (UPDLOCK, HOLDLOCK)
        WHERE t.SourceId IN (@S7, @S9);

    INSERT INTO vendor.Operations_Forecast_Archive
    (
        Id, API_Log_Id, SourceId, GroupId, SubgroupId, CategoryId, CategoryDate, OperationId, OperationValue,
        ReportDate, ReportHour, VintageAt, dlp_last_update, update_timestamp, IsDLP, ArchivedAtUtc, ArchivedReason
    )
        SELECT t.Id, t.API_Log_Id, t.SourceId, t.GroupId, t.SubgroupId, t.CategoryId, t.CategoryDate, t.OperationId, t.OperationValue,
               t.ReportDate, t.ReportHour, t.VintageAt, t.dlp_last_update, t.update_timestamp, t.IsDLP, SYSUTCDATETIME(), 'ADOPTED_BY_DLP'
            FROM vendor.Operations_Forecast AS t
            WHERE t.SourceId IN (@S7, @S9);

    SET @Copied = @@ROWCOUNT;

    IF (@Copied <> @Rows)
        BEGIN
            SET @Msg = CONCAT(N'PG-H3: copied ', @Copied, N' of ', @Rows, N' source 7/9 row(s). Rolling back.');
            THROW 51746, @Msg, 1;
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
            SET @Msg = CONCAT(N'PG-H3 GRANT POST-CHECK FAILED (', LEFT(@MissingGrants, 1500), N'). Rolling back.');
            THROW 51749, @Msg, 1;
        END

    SET @Marker = CONVERT(NVARCHAR(100), CONCAT(N'PG-H3 archived ', @Copied, N' rows ', CONVERT(NVARCHAR(30), SYSUTCDATETIME(), 126), N' UTC'));

    EXEC sp_addextendedproperty @name = N'DLP_OF_PG_H3', @value = @Marker,
         @level0type = N'SCHEMA', @level0name = N'vendor', @level1type = N'TABLE', @level1name = N'Operations_Forecast';

    COMMIT TRANSACTION;

    PRINT CONCAT(N'PG-H3 done: ', @Copied, N' row(s) of sources 7 and 9 copied to vendor.Operations_Forecast_Archive (ADOPTED_BY_DLP); marker DLP_OF_PG_H3 set. Next: re-run PG-H1, enable the step, run the catch-up.');
END TRY
BEGIN CATCH
    IF (XACT_STATE() <> 0)
        BEGIN
            ROLLBACK TRANSACTION;
        END

    SET @Msg = CONCAT(N'PG-H3 FAILED (', ERROR_NUMBER(), N'): ', ERROR_MESSAGE(), N' Nothing was archived.');
    RAISERROR(N'%s', 16, 1, @Msg);
END CATCH
GO

SET NOEXEC OFF;
GO
