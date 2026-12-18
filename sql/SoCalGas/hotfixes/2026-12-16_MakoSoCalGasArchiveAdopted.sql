USE [Mako];
GO

-- =====================================================================================
-- SC-H3 - Mako: archive every legacy source-1 row before DLP.merge_socalgas adopts them
-- (SoCalGas design §9.6 "archive before adopt", §9.10 SC-H3, X4; facts §13a item 4)
--
-- WHERE IT RUNS    ARMH-OPSDB01 / Mako. 🔒 PROD write: owner only.
-- ORDER (§10)      Step 8, the switch (an evening after 22:40 CT):
--                    1. vendor.API_Info 3, 6, 7 -> IsActive = 0;
--                    2. THIS script;
--                    3. enable the step (core.AdditionalProcesses.Enabled = 1 for
--                       'Mako.DLP.merge_socalgas'); catch-up EXEC Mako.DLP.merge_socalgas
--                       @MaxSeconds = 1800; until it prints "caught up".
-- WHAT IT CHANGES  ONE transaction: copies every row of source 1 ("SoCalGas Daily Operations",
--                  the only ADOPTED SoCalGas source; 4 and 5 are live-only and never touched)
--                  into vendor.Operations_Forecast_Archive with ArchivedReason 'ADOPTED_BY_DLP',
--                  Ids kept. Verifies the copy count, re-checks the grants, sets marker
--                  DLP_OF_SC_H3. Changes nothing in vendor.Operations_Forecast.
-- GUARDS           Refuses, changing nothing, unless: SH1 ran (the archive exists); API_Info 3, 6
--                  and 7 are inactive (no legacy row can arrive mid-copy); NO source-1 row is
--                  merge-written yet (IsDLP = 1: the merge would already have overwritten
--                  originals - archive first); source 1 holds >= 272,277 rows (§13a item 4).
--                  A re-run after success finds the marker and skips.
-- REVERT           None needed: the archive is additive. To restore source 1 after a rollback
--                  (§9.11), re-insert from the archive WHERE ArchivedReason = 'ADOPTED_BY_DLP'
--                  (SET IDENTITY_INSERT vendor.Operations_Forecast ON keeps the Ids) after deleting
--                  the merge-written source-1 rows.
-- =====================================================================================

SET NOCOUNT ON;
GO

DECLARE @Problems NVARCHAR(4000) = N'',
        @Bad      NVARCHAR(1000),
        @S1       SMALLINT,
        @n        BIGINT;

IF (EXISTS (
        SELECT 1
            FROM sys.extended_properties AS ep
            WHERE ep.class = 1
              AND ep.major_id = OBJECT_ID(N'vendor.Operations_Forecast')
              AND ep.minor_id = 0
              AND ep.name = N'DLP_OF_SC_H3'
    ))
    BEGIN
        PRINT N'SC-H3: already done (marker DLP_OF_SC_H3); nothing to do.';
        SET NOEXEC ON;
    END
GO

DECLARE @Problems NVARCHAR(4000) = N'',
        @Bad      NVARCHAR(1000),
        @S1       SMALLINT,
        @n        BIGINT;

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
    WHERE a.Name IN ('SoCalGas Daily Operations', 'SoCalGas Daily Operations (Hourly)', 'SoCalGas Maintenance Impact')
      AND a.IsActive = 1;

IF (@Bad IS NOT NULL)
    BEGIN
        SET @Problems += CONCAT(N' Legacy API rows still active (set IsActive = 0 first, §10 step 8): ', @Bad, N'.');
    END

SELECT @S1 = s.Id
    FROM vendor.Operations_Forecast_Source AS s
    WHERE s.Name = 'SoCalGas Daily Operations';

IF (@S1 IS NULL)
    BEGIN
        SET @Problems += N' Source "SoCalGas Daily Operations" does not resolve.';
    END
ELSE
    BEGIN
        IF (EXISTS (
                SELECT 1
                    FROM vendor.Operations_Forecast AS t
                    WHERE t.SourceId = @S1
                      AND t.IsDLP = 1
            ))
            BEGIN
                SET @Problems += N' Source 1 already holds merge-written rows (IsDLP = 1): the merge ran before the archive. Disable the step and inspect; originals of adopted rows are lost from the table.';
            END

        SELECT @n = COUNT_BIG(*)
            FROM vendor.Operations_Forecast AS t
            WHERE t.SourceId = @S1;

        IF (@n < 272277)
            BEGIN
                SET @Problems += CONCAT(N' Source 1 holds ', @n, N' row(s), fewer than the 272,277 of 2026-12-16.');
            END
    END

IF (@Problems <> N'')
    BEGIN
        RAISERROR(N'SC-H3 refused, nothing changed:%s', 16, 1, @Problems);
        SET NOEXEC ON;
    END
GO

SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @S1            SMALLINT,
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

SELECT @S1 = s.Id
    FROM vendor.Operations_Forecast_Source AS s
    WHERE s.Name = 'SoCalGas Daily Operations';

BEGIN TRY
    BEGIN TRANSACTION;

    SELECT @Rows = COUNT_BIG(*)
        FROM vendor.Operations_Forecast AS t WITH (UPDLOCK, HOLDLOCK)
        WHERE t.SourceId = @S1;

    INSERT INTO vendor.Operations_Forecast_Archive
    (
        Id, API_Log_Id, SourceId, GroupId, SubgroupId, CategoryId, CategoryDate, OperationId, OperationValue,
        ReportDate, ReportHour, VintageAt, dlp_last_update, update_timestamp, IsDLP, ArchivedAtUtc, ArchivedReason
    )
        SELECT t.Id, t.API_Log_Id, t.SourceId, t.GroupId, t.SubgroupId, t.CategoryId, t.CategoryDate, t.OperationId, t.OperationValue,
               t.ReportDate, t.ReportHour, t.VintageAt, t.dlp_last_update, t.update_timestamp, t.IsDLP, SYSUTCDATETIME(), 'ADOPTED_BY_DLP'
            FROM vendor.Operations_Forecast AS t
            WHERE t.SourceId = @S1;

    SET @Copied = @@ROWCOUNT;

    IF (@Copied <> @Rows)
        BEGIN
            SET @Msg = CONCAT(N'SC-H3: copied ', @Copied, N' of ', @Rows, N' source-1 row(s). Rolling back.');
            THROW 51744, @Msg, 1;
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
            SET @Msg = CONCAT(N'SC-H3 GRANT POST-CHECK FAILED (', LEFT(@MissingGrants, 1500), N'). Rolling back.');
            THROW 51749, @Msg, 1;
        END

    SET @Marker = CONVERT(NVARCHAR(100), CONCAT(N'SC-H3 archived ', @Copied, N' rows ', CONVERT(NVARCHAR(30), SYSUTCDATETIME(), 126), N' UTC'));

    EXEC sp_addextendedproperty @name = N'DLP_OF_SC_H3', @value = @Marker,
         @level0type = N'SCHEMA', @level0name = N'vendor', @level1type = N'TABLE', @level1name = N'Operations_Forecast';

    COMMIT TRANSACTION;

    PRINT CONCAT(N'SC-H3 done: ', @Copied, N' source-1 row(s) copied to vendor.Operations_Forecast_Archive (ADOPTED_BY_DLP); marker DLP_OF_SC_H3 set. Next: enable the step and run the catch-up.');
END TRY
BEGIN CATCH
    IF (XACT_STATE() <> 0)
        BEGIN
            ROLLBACK TRANSACTION;
        END

    SET @Msg = CONCAT(N'SC-H3 FAILED (', ERROR_NUMBER(), N'): ', ERROR_MESSAGE(), N' Nothing was archived.');
    RAISERROR(N'%s', 16, 1, @Msg);
END CATCH
GO

SET NOEXEC OFF;
GO
