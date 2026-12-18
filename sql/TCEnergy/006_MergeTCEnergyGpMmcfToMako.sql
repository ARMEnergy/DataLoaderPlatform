USE [Mako];
GO

-- =====================================================================================
-- TCEnergy H6 - Mako: DLP.merge_tcenergy_gpmmcf (#23 derived from the JSON; design T1, §9.2, §9.4,
-- TC12, TC13, P6, R2, R4)
--
-- WHERE IT RUNS    ARMH-OPSDB01 / Mako (reads TCEnergy.arm read-only). 🔒 PROD write: owner only.
-- NUMBERING        Numbered after 004 to sit with this loader's scripts, but NOT run with 001-004:
--                  it runs at the cutover, after the Mako hotfixes it depends on (ORDER below).
-- ORDER (§10)      Step 7, AFTER H4 (it names H4's columns and needs ProratedNOM / [800NOM]
--                  nullable), in the same window as H5. Then H7, H7b. The core.AdditionalProcesses
--                  row (registered Enabled = 0, ProcessOrder 2, by
--                  sql/Core/hotfixes/2026-12-16_AddTCEnergy.sql) is enabled at the switch (step 8)
--                  ONLY IF gate G-T1 passed (arm.usp_CompareArmToMako @TablePair = N'GpMmcf').
--                  Otherwise #23 stays on the legacy (API_Info 23 active) - TC12.
-- WHAT IT CHANGES  CREATE OR ALTER PROCEDURE DLP.merge_tcenergy_gpmmcf. Nothing else. A final batch
--                  re-checks the WCSB dashboard grants.
--
-- ⚠ canada.NGTL_GP_MMCF CARRIES THE WCSB DASHBOARD'S OBJECT GRANTS (§13a item 1). This proc only
--   UPDATEs and INSERTs rows (never DELETE, never DDL), which keeps them. Readers of the TABLE see
--   PUBLISHED (HTML-convention) signs; normalisation lives only in the view (H7b).
--
-- HOW IT RUNS  Called with no arguments by core.usp_RunAdditionalProcesses after every TCEnergy
--   run (ProcessText = the bare name 'Mako.DLP.merge_tcenergy_gpmmcf'); its own step, so #23 can be
--   held back or rolled back alone (TC12). A session applock 'DLP.merge_tcenergy_gpmmcf'
--   (timeout 0) makes a second caller PRINT and skip. One part:
--     @lo   = MAX(canada.NGTL_GP_MMCF.dlp_last_update) - @LookbackMinutes (NULL -> 1900-01-01)
--     @upTo = MAX(TCEnergy.arm.GdsrValue.ModifiedAtUtc), fixed at the start
--     touched gas days = days with an arm.GdsrValue stamp in (@lo, @upTo], each with its day stamp;
--     walked by the composite cursor (day stamp, gas day), @BatchDays at a time, within @MaxSeconds.
--     Per batch, ONE transaction: MERGE a target CTE filtered to the batch's as-of dates
--     (gas day + 1), USING TCEnergy.arm.vw_Mako_NgtlGpMmcf for those gas days, ON (ReportDate,
--     VolumeSummary):
--       MATCHED AND (dlp_last_update IS NULL OR < day stamp) -> UPDATE ProratedNOM,
--            ExtrapolatedVOL, [800NOM], IsLegacySignConvention; RecordDate = update_timestamp = now,
--            API_Log_Id = NULL, dlp_last_update = day stamp, IsDLP = 1
--       NOT MATCHED BY TARGET -> INSERT (e.g. as-of 2023-06-02, which the legacy lacks; the old-era
--            as-of 2021-09-11..2021-11-15 rows exist and are updated)
--       NEVER DELETES: label equality is part of gate G-T1 instead (§10 step 5).
--     then conduit.usp_Log_Loader_Results 'TCEnergy', 'canada.NGTL_GP_MMCF', COMMIT.
--   The derivation itself (factor 35.30096, DECIMAL rounding, SD/OBA ROUND(x, 1), the old-era
--   Json -> Html sign conversion) lives ONLY in TCEnergy.arm.vw_Mako_NgtlGpMmcf (R4).
--   TC13: as-of dates in TCEnergy.arm.GpMmcfLegacyKeepAsOf are absent from that view, so this proc
--   never writes them. Shipped empty = the proposed default (the JSON final replaces the legacy
--   values on the version-difference days). Fill it BEFORE the switch catch-up if the owner picks
--   the alternative.
--
-- BUDGET  @MaxSeconds 300 per call. The switch catch-up (~1,925 gas days x 21 rows) is a MANUAL run
--   by the owner (§10 step 8), repeated until it prints "caught up":
--       EXEC Mako.DLP.merge_tcenergy_gpmmcf @MaxSeconds = 1800;
-- ERRORS  Re-thrown as raised; surfaces as ADDPROC_FAILED. The loader's success is never changed.
-- @CaughtUp  Optional, LAST parameter, BIT = NULL OUTPUT (added 2026-12-18 for the switch
--   script hotfixes/2026-12-18_MakoTcEnergySwitchDlpOn.sql, which loops on it):
--     1    = the proc caught up (exactly where it PRINTs "caught up");
--     0    = it stopped with work left (the @MaxSeconds budget ran out);
--     NULL = it did nothing, because another session holds the applock (it is reset to
--            NULL on entry, so a value passed in never survives a skip).
--   An error is still THROWn, so OUTPUT is not returned then. Callers passing no parameters
--   (core.AdditionalProcesses runs the bare name) behave exactly as before.
-- REVERT  Disable the step (core.AdditionalProcesses.Enabled = 0 for this ProcessText) and set
--         vendor.API_Info 23 back to IsActive = 1 (§9.8), then, if wanted,
--         DROP PROCEDURE DLP.merge_tcenergy_gpmmcf; (a new object: no earlier definition exists).
-- =====================================================================================

SET NOCOUNT ON;
GO

-- -------------------------------------------------------------------------------------
-- Preconditions (read-only). A refusal sets NOEXEC ON: the CREATE below compiles but does not run.
-- -------------------------------------------------------------------------------------
DECLARE @Problems      NVARCHAR(4000) = N'',
        @Bad           NVARCHAR(2000),
        @MissingGrants NVARCHAR(1000),
        @Kept          INT,
        @BadCount      INT;

SELECT @Bad = STRING_AGG(n.ColumnName, N', ')
    FROM (
        VALUES (N'dlp_last_update'), (N'update_timestamp'), (N'IsDLP'), (N'IsLegacySignConvention')
    ) AS n (ColumnName)
        LEFT JOIN sys.columns AS c
            ON  c.object_id = OBJECT_ID(N'canada.NGTL_GP_MMCF')
            AND c.name = n.ColumnName
    WHERE c.column_id IS NULL
       OR (n.ColumnName = N'dlp_last_update' AND (TYPE_NAME(c.user_type_id) <> N'datetime2' OR c.scale <> 3));

IF (@Bad IS NOT NULL)
    BEGIN
        SET @Problems += CONCAT(N' canada.NGTL_GP_MMCF lacks (or mistypes) ', @Bad, N' (run H4 first).');
    END

IF (COLUMNPROPERTY(OBJECT_ID(N'canada.NGTL_GP_MMCF'), N'API_Log_Id', 'AllowsNull') = 0
    OR COLUMNPROPERTY(OBJECT_ID(N'canada.NGTL_GP_MMCF'), N'ProratedNOM', 'AllowsNull') = 0
    OR COLUMNPROPERTY(OBJECT_ID(N'canada.NGTL_GP_MMCF'), N'800NOM', 'AllowsNull') = 0
    OR OBJECT_ID(N'canada.NGTL_GP_MMCF_Removed', N'U') IS NULL)
    BEGIN
        SET @Problems += N' H4 has not completed (API_Log_Id / ProratedNOM / [800NOM] still NOT NULL, or no _Removed archive).';
    END

IF (DB_ID(N'TCEnergy') IS NULL
    OR OBJECT_ID(N'TCEnergy.arm.vw_Mako_NgtlGpMmcf', N'V') IS NULL
    OR OBJECT_ID(N'TCEnergy.arm.GdsrValue', N'U') IS NULL
    OR OBJECT_ID(N'TCEnergy.arm.GpMmcfLegacyKeepAsOf', N'U') IS NULL)
    BEGIN
        SET @Problems += N' Database TCEnergy or arm.vw_Mako_NgtlGpMmcf / arm.GdsrValue / arm.GpMmcfLegacyKeepAsOf is missing (run sql/TCEnergy/001-003).';
    END
ELSE
    BEGIN
        EXEC sp_executesql
            N'SELECT @n = COUNT(*)
                  FROM TCEnergy.arm.GpMmcfLegacyKeepAsOf;',
            N'@n INT OUTPUT',
            @n = @Kept OUTPUT;

        PRINT CONCAT(N'H6: TC13 - ', @Kept, N' as-of date(s) kept as legacy (TCEnergy.arm.GpMmcfLegacyKeepAsOf); ',
                     CASE WHEN @Kept = 0 THEN N'the proposed default: the JSON final replaces every version-difference day.' ELSE N'those dates are never written.' END);
    END

IF (SCHEMA_ID(N'DLP') IS NULL
    OR OBJECT_ID(N'conduit.usp_Log_Loader_Results', N'P') IS NULL
    OR TYPE_ID(N'conduit.Merge_Results') IS NULL)
    BEGIN
        SET @Problems += N' Schema DLP, conduit.usp_Log_Loader_Results or conduit.Merge_Results is missing.';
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
        SET @Problems += CONCAT(N' The WCSB dashboard grants are missing (', @MissingGrants, N'); restore them first.');
    END

-- The three DLP columns the merge writes, on EVERY Mako table it writes, typed as the hotfix that adds
-- them creates them (none exists in production until that hotfix has run). Lists each missing or
-- mistyped table.column with the hotfix that adds it.
SELECT @Bad = STRING_AGG(CAST(CONCAT(t.TableName, N'.', n.ColumnName, CASE WHEN c.column_id IS NOT NULL THEN CONCAT(N' is ', a.TypeName) END,
                                     N' (', t.AddedBy, N')') AS NVARCHAR(MAX)), N', ') WITHIN GROUP (ORDER BY t.AddedBy, t.TableName, n.ColumnName),
       @BadCount = COUNT(*)
    FROM (
        VALUES (N'canada.NGTL_GP_MMCF', N'H4: hotfixes/2026-12-16_MakoTcEnergyNgtlGpMmcf.sql')
    ) AS t (TableName, AddedBy)
        CROSS JOIN (
            VALUES (N'dlp_last_update', N'datetime2(3)'),
                   (N'update_timestamp',    N'datetime'),
                   (N'IsDLP',               N'bit')
        ) AS n (ColumnName, TypeName)
        LEFT JOIN sys.columns AS c
            ON  c.object_id = OBJECT_ID(t.TableName, N'U')
            AND c.name = n.ColumnName
        CROSS APPLY (
            SELECT CASE
                       WHEN TYPE_NAME(c.user_type_id) = N'datetime2' THEN CONCAT(N'datetime2(', c.scale, N')')
                       ELSE TYPE_NAME(c.user_type_id)
                   END AS TypeName
        ) AS a
    WHERE c.column_id IS NULL
       OR a.TypeName <> n.TypeName;

IF (@Bad IS NOT NULL)
    BEGIN
        SET @Problems += CONCAT(N' ', @BadCount, N' DLP column(s) missing or mistyped (want dlp_last_update datetime2(3), ',
                                N'update_timestamp datetime, IsDLP bit; run the hotfix named first): ', @Bad, N'.');
    END

IF (@Problems <> N'')
    BEGIN
        RAISERROR(N'H6 refused, nothing changed. This script runs at the switch, after its Mako hotfixes, not with 001-004. Any ''Invalid column name'' errors that follow are SQL Server compiling the skipped procedure; it is NOT created. Problems:%s', 16, 1, @Problems);
        SET NOEXEC ON;
    END
GO

CREATE OR ALTER PROCEDURE DLP.merge_tcenergy_gpmmcf
    @BatchDays       INT = 500,   -- touched gas days per transaction
    @MaxSeconds      INT = 300,   -- stop starting new batches after this
    @LookbackMinutes INT = 60,    -- re-read window behind the Mako watermark
    @CaughtUp        BIT = NULL OUTPUT  -- 1 caught up, 0 stopped with work left, NULL skipped (applock held)
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    -- NULL unless this call decides below; a skip on the applock leaves it NULL.
    SET @CaughtUp = NULL;

    DECLARE @MergeResults conduit.Merge_Results;

    DECLARE @now        DATETIME     = CURRENT_TIMESTAMP,
            @started    DATETIME2(3) = SYSUTCDATETIME(),
            @LoaderName VARCHAR(150) = 'TCEnergy',
            @TableName  VARCHAR(150) = 'canada.NGTL_GP_MMCF',
            @lo         DATETIME2(3),
            @upTo       DATETIME2(3),
            @cStamp     DATETIME2(3) = '0001-01-01',
            @cDay       DATE         = '0001-01-01',
            @PartDone   BIT          = 0,
            @lock       INT,
            @Batches    INT          = 0;

    -- Touched GAS days (the arm key) with their day stamps; Mako keys on gas day + 1.
    DECLARE @Days TABLE
    (
        Day      DATE         NOT NULL PRIMARY KEY,
        DayStamp DATETIME2(3) NOT NULL,
        UNIQUE (DayStamp, Day)
    );

    DECLARE @Batch TABLE
    (
        Day      DATE         NOT NULL PRIMARY KEY,
        DayStamp DATETIME2(3) NOT NULL
    );

    IF (@BatchDays IS NULL OR @BatchDays < 1)
        BEGIN
            SET @BatchDays = 500;
        END

    IF (@MaxSeconds IS NULL OR @MaxSeconds < 1)
        BEGIN
            SET @MaxSeconds = 300;
        END

    IF (@LookbackMinutes IS NULL OR @LookbackMinutes < 0)
        BEGIN
            SET @LookbackMinutes = 60;
        END

    EXEC @lock = sp_getapplock @Resource = N'DLP.merge_tcenergy_gpmmcf', @LockMode = 'Exclusive',
                               @LockOwner = 'Session', @LockTimeout = 0;

    IF (@lock < 0)
        BEGIN
            PRINT 'DLP.merge_tcenergy_gpmmcf is already running in another session; skipped.';
            RETURN;
        END

    BEGIN TRY

    SELECT @lo = DATEADD(MINUTE, -@LookbackMinutes, MAX(t.dlp_last_update))
        FROM canada.NGTL_GP_MMCF AS t;

    IF (@lo IS NULL)
        BEGIN
            SET @lo = '1900-01-01';
        END

    SELECT @upTo = MAX(v.ModifiedAtUtc)
        FROM TCEnergy.arm.GdsrValue AS v;

    INSERT INTO @Days (Day, DayStamp)
        SELECT v.GasDay, MAX(v.ModifiedAtUtc)
            FROM TCEnergy.arm.GdsrValue AS v
            WHERE v.ModifiedAtUtc > @lo
              AND v.ModifiedAtUtc <= @upTo
            GROUP BY v.GasDay;

    WHILE (@PartDone = 0 AND DATEDIFF(SECOND, @started, SYSUTCDATETIME()) < @MaxSeconds)
        BEGIN
            DELETE FROM @Batch;

            INSERT INTO @Batch (Day, DayStamp)
                SELECT TOP (@BatchDays) d.Day, d.DayStamp
                    FROM @Days AS d
                    WHERE d.DayStamp > @cStamp
                       OR (d.DayStamp = @cStamp AND d.Day > @cDay)
                    ORDER BY d.DayStamp, d.Day;

            IF (@@ROWCOUNT = 0)
                BEGIN
                    SET @PartDone = 1;
                    BREAK;
                END

            DELETE FROM @MergeResults;
            SET @now = CURRENT_TIMESTAMP;

            BEGIN TRANSACTION;

            WITH dst AS (
                SELECT t.*
                    FROM canada.NGTL_GP_MMCF AS t
                    WHERE t.ReportDate IN (
                            SELECT DATEADD(DAY, 1, b.Day)
                                FROM @Batch AS b
                          )
            ),
            src AS (
                SELECT v.ReportDate, v.VolumeSummary, v.ProratedNOM, v.ExtrapolatedVOL, v.[800NOM], v.IsLegacySignConvention, b.DayStamp
                    FROM TCEnergy.arm.vw_Mako_NgtlGpMmcf AS v
                        JOIN @Batch AS b
                            ON b.Day = v.GasDay
            )
            MERGE INTO dst
            USING src
                ON  dst.ReportDate = src.ReportDate
                AND dst.VolumeSummary = src.VolumeSummary
            WHEN MATCHED AND (dst.dlp_last_update IS NULL OR dst.dlp_last_update < src.DayStamp) THEN
                UPDATE SET
                    dst.RecordDate = @now,
                    dst.API_Log_Id = NULL,
                    dst.ProratedNOM = src.ProratedNOM,
                    dst.ExtrapolatedVOL = src.ExtrapolatedVOL,
                    dst.[800NOM] = src.[800NOM],
                    dst.IsLegacySignConvention = src.IsLegacySignConvention,
                    dst.dlp_last_update = src.DayStamp,
                    dst.update_timestamp = @now,
                    dst.IsDLP = 1
            WHEN NOT MATCHED BY TARGET THEN
                INSERT (RecordDate, API_Log_Id, VolumeSummary, ProratedNOM, ExtrapolatedVOL, [800NOM], ReportDate,
                        IsLegacySignConvention, dlp_last_update, update_timestamp, IsDLP)
                VALUES (@now, NULL, src.VolumeSummary, src.ProratedNOM, src.ExtrapolatedVOL, src.[800NOM], src.ReportDate,
                        src.IsLegacySignConvention, src.DayStamp, @now, 1)
            OUTPUT $action INTO @MergeResults (Action);

            EXEC conduit.usp_Log_Loader_Results @LoaderName, @TableName, @MergeResults;

            COMMIT TRANSACTION;

            SELECT TOP (1) @cStamp = b.DayStamp,
                           @cDay = b.Day
                FROM @Batch AS b
                ORDER BY b.DayStamp DESC, b.Day DESC;

            SET @Batches += 1;
        END

    EXEC sp_releaseapplock @Resource = N'DLP.merge_tcenergy_gpmmcf', @LockOwner = 'Session';

    IF (@PartDone = 1)
        BEGIN
            SET @CaughtUp = 1;
            PRINT CONCAT('DLP.merge_tcenergy_gpmmcf: caught up (', @Batches, ' batch(es)).');
        END
    ELSE
        BEGIN
            SET @CaughtUp = 0;
            PRINT CONCAT('DLP.merge_tcenergy_gpmmcf: NOT caught up - the ', @MaxSeconds, ' s budget ran out after ', @Batches,
                         ' batch(es). The next run resumes from the watermark.');
        END

    END TRY
    BEGIN CATCH
        IF (XACT_STATE() <> 0)
            BEGIN
                ROLLBACK TRANSACTION;
            END

        IF (APPLOCK_MODE('public', N'DLP.merge_tcenergy_gpmmcf', 'Session') <> 'NoLock')
            BEGIN
                EXEC sp_releaseapplock @Resource = N'DLP.merge_tcenergy_gpmmcf', @LockOwner = 'Session';
            END;

        THROW;
    END CATCH
END;
GO

-- -------------------------------------------------------------------------------------
-- Grant post-check (§9.7): this proc writes the granted table.
-- -------------------------------------------------------------------------------------
DECLARE @MissingGrants NVARCHAR(1000),
        @Msg           NVARCHAR(2048);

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
        SET @Msg = CONCAT(N'H6 GRANT POST-CHECK FAILED: ', @MissingGrants, N'. Restore the grants; the WCSB dashboard is cut off.');
        THROW 51729, @Msg, 1;
    END
ELSE
    BEGIN
        PRINT N'H6: DLP.merge_tcenergy_gpmmcf in place; WCSB dashboard grants intact.';
    END
GO

SET NOEXEC OFF;
GO
