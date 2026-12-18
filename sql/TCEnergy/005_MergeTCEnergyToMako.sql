USE [Mako];
GO

-- =====================================================================================
-- TCEnergy H5 - Mako: DLP.merge_tcenergy (#24, #25, #16; design §9.1, §9.2, §9.3, §9.5, P6, R2, R4)
--
-- WHERE IT RUNS    ARMH-OPSDB01 / Mako (reads TCEnergy.arm read-only). 🔒 PROD write: owner only.
-- NUMBERING        Numbered after 004 to sit with this loader's scripts, but NOT run with 001-004:
--                  it runs at the cutover, after the Mako hotfixes it depends on (ORDER below).
-- ORDER (§10)      Step 7, AFTER H1, H2 and H3: CREATE PROCEDURE fails on a column an existing
--                  table lacks, and the merge writes FT-D in TJ, so H3's correction must be in
--                  place. Then H6, H7, H7b. The core.AdditionalProcesses row (registered
--                  Enabled = 0, ProcessOrder 1, by sql/Core/hotfixes/2026-12-16_AddTCEnergy.sql) is
--                  enabled at the switch (step 8), after the manual catch-up below.
-- WHAT IT CHANGES  CREATE OR ALTER PROCEDURE DLP.merge_tcenergy. Nothing else. A final batch
--                  re-checks the WCSB dashboard grants (§9.7; this script touches neither object).
--
-- HOW IT RUNS  Called with no arguments by core.usp_RunAdditionalProcesses after every TCEnergy
--   run (ProcessText = the bare name 'Mako.DLP.merge_tcenergy'). A session applock
--   'DLP.merge_tcenergy' (timeout 0) makes a second caller PRINT and skip.
--   Parts, in order: DOP (#24) -> Outages (#25) -> GasDaySummary (#16). Per part:
--     @lo   = MAX(dlp_last_update) - @LookbackMinutes   (index seek; NULL -> 1900-01-01)
--     @upTo = MAX(base ModifiedAtUtc), fixed at the start, so the loop never chases new writes
--     touched days = the days with a base-table stamp in (@lo, @upTo], each with its DAY STAMP
--       = the day's greatest stamp (a seek on IX_<base>_ModifiedAtUtc; base = arm.DopVersion /
--       arm.ChartDay / arm.GdsrValue). arm.GdsrDay is not a base: no Mako table stores AsOf.
--     walk the touched days by the composite cursor (day stamp, day) (R2), @BatchDays at a time,
--     while fewer than @MaxSeconds have passed since the proc started. Per batch, ONE
--     transaction: MERGE a target CTE FILTERED TO THE BATCH'S DAYS (so NOT MATCHED BY SOURCE can
--     never reach another day), USING the arm.vw_Mako_* view rows for those days (a key seek),
--     then conduit.usp_Log_Loader_Results 'TCEnergy', COMMIT.
--   No touched days -> no batch and no log row (the step runs after every 15-minute run).
--   MERGE branches:
--     NgtlE6M3      ON ScheduledDate. Update by the stamp rule; insert. Never deletes.
--     NgtlOutages   ON GasDay. arm tombstone -> DELETE; update by the stamp rule; insert.
--     GasDaySummary ON (ReportDate, Group, Category). Update by the stamp rule; insert;
--                   NOT MATCHED BY SOURCE -> DELETE, within the batch's days and the mapped
--                   categories only (a pair the vendor stopped serving, or a fabricated zero H1
--                   missed). The target CTE is restricted to the 23 mapped categories.
--   THE STAMP RULE: MATCHED AND (dst.dlp_last_update IS NULL OR < src.DayStamp). arm stamps
--   only on a change, so "the day stamp is newer than what Mako took" means "the day changed".
--   Both are DATETIME2(3), so the comparison is exact and an unchanged day is never re-updated.
--   A legacy-written row (conduit NULL) is stamped once by the catch-up even when identical.
--   Written on update/insert: RecordDate = update_timestamp = now (server-local DATETIME),
--   API_Log_Id = NULL, dlp_last_update = the day stamp, IsDLP = 1.
--
-- BUDGET  @MaxSeconds 300 per call (the chain budget AdditionalProcessesTimeoutSeconds 1800 covers
--   both steps). The switch catch-up (~2,700 DOP dates, ~870 chart days, ~1,925 gas days x 53 rows)
--   is a MANUAL run by the owner (§10 step 8), repeated until it prints "caught up":
--       EXEC Mako.DLP.merge_tcenergy @MaxSeconds = 1800;
--   While it holds the applock the scheduled step skips. One conduit.Loader_Log row per batch.
-- ERRORS  Re-thrown as raised; surfaces as ADDPROC_FAILED and in the run's failure email. The
--   loader's own success is never changed (§9.2).
-- @CaughtUp  Optional, LAST parameter, BIT = NULL OUTPUT (added 2026-12-18 for the switch
--   script hotfixes/2026-12-18_MakoTcEnergySwitchDlpOn.sql, which loops on it):
--     1    = the proc caught up (exactly where it PRINTs "caught up");
--     0    = it stopped with work left (the @MaxSeconds budget ran out);
--     NULL = it did nothing, because another session holds the applock (it is reset to
--            NULL on entry, so a value passed in never survives a skip).
--   An error is still THROWn, so OUTPUT is not returned then. Callers passing no parameters
--   (core.AdditionalProcesses runs the bare name) behave exactly as before.
-- REVERT  Disable the step first (core.AdditionalProcesses.Enabled = 0 for this ProcessText),
--         then DROP PROCEDURE DLP.merge_tcenergy; (a new object: no earlier definition exists).
--         Rollback of the feeds themselves is §9.8 (API_Info 16/24/25 back to IsActive = 1).
-- =====================================================================================

SET NOCOUNT ON;
GO

-- -------------------------------------------------------------------------------------
-- Preconditions (read-only). A refusal sets NOEXEC ON: the CREATE below compiles but does not run.
-- -------------------------------------------------------------------------------------
DECLARE @Problems      NVARCHAR(4000) = N'',
        @Bad           NVARCHAR(2000),
        @MissingGrants NVARCHAR(1000),
        @BadCount      INT;

DECLARE @Need TABLE (TableName NVARCHAR(128) NOT NULL, ColumnName SYSNAME NOT NULL);

INSERT INTO @Need (TableName, ColumnName)
    SELECT t.TableName, n.ColumnName
        FROM (
            VALUES (N'vendor.TC_Energy_Gas_Day_Summary'), (N'canada.TC_Energy_NGTL_E6M3'), (N'canada.TC_Energy_NGTL_Outages')
        ) AS t (TableName)
            CROSS JOIN (
                VALUES (N'dlp_last_update'), (N'update_timestamp'), (N'IsDLP')
            ) AS n (ColumnName);

INSERT INTO @Need (TableName, ColumnName)
    VALUES (N'vendor.TC_Energy_Gas_Day_Summary', N'IsLegacySignConvention'),
           (N'canada.TC_Energy_NGTL_E6M3',       N'PublishedAt'),
           (N'canada.TC_Energy_NGTL_E6M3',       N'EgatCGDText'),
           (N'canada.TC_Energy_NGTL_E6M3',       N'EgatNGDText'),
           (N'canada.TC_Energy_NGTL_E6M3',       N'FoothillsSkCGDText'),
           (N'canada.TC_Energy_NGTL_E6M3',       N'FoothillsSkNGDText'),
           (N'canada.TC_Energy_NGTL_E6M3',       N'WgatCGDText'),
           (N'canada.TC_Energy_NGTL_E6M3',       N'WgatNGDText'),
           (N'canada.TC_Energy_NGTL_E6M3',       N'FoothillsBcCGDText'),
           (N'canada.TC_Energy_NGTL_E6M3',       N'FoothillsBcNGDText'),
           (N'canada.TC_Energy_NGTL_E6M3',       N'NedaCGDText'),
           (N'canada.TC_Energy_NGTL_E6M3',       N'NedaNGDText'),
           (N'canada.TC_Energy_NGTL_E6M3',       N'UsjrCGDText'),
           (N'canada.TC_Energy_NGTL_E6M3',       N'UsjrNGDText');

SELECT @Bad = STRING_AGG(CONCAT(n.TableName, N'.', n.ColumnName), N', ')
    FROM @Need AS n
        LEFT JOIN sys.columns AS c
            ON  c.object_id = OBJECT_ID(n.TableName)
            AND c.name = n.ColumnName
    WHERE c.column_id IS NULL
       OR (n.ColumnName = N'dlp_last_update' AND (TYPE_NAME(c.user_type_id) <> N'datetime2' OR c.scale <> 3));

IF (@Bad IS NOT NULL)
    BEGIN
        SET @Problems += CONCAT(N' Missing or wrongly typed columns (run H1, H2 and H3 first): ', LEFT(@Bad, 800), N'.');
    END

IF (COLUMNPROPERTY(OBJECT_ID(N'vendor.TC_Energy_Gas_Day_Summary'), N'API_Log_Id', 'AllowsNull') = 0
    OR COLUMNPROPERTY(OBJECT_ID(N'canada.TC_Energy_NGTL_E6M3'), N'API_Log_Id', 'AllowsNull') = 0
    OR COLUMNPROPERTY(OBJECT_ID(N'canada.TC_Energy_NGTL_Outages'), N'API_Log_Id', 'AllowsNull') = 0)
    BEGIN
        SET @Problems += N' API_Log_Id is still NOT NULL on one of the three tables (run H1, H2 and H3 first).';
    END

IF (NOT EXISTS (
        SELECT 1
            FROM sys.indexes
            WHERE object_id = OBJECT_ID(N'vendor.TC_Energy_Gas_Day_Summary')
              AND name = N'UX_TC_Energy_Gas_Day_Summary_NaturalKey'
              AND is_unique = 1
    )
    OR OBJECT_ID(N'vendor.TC_Energy_Gas_Day_Summary_Removed', N'U') IS NULL)
    BEGIN
        SET @Problems += N' H1 has not completed (no UX_TC_Energy_Gas_Day_Summary_NaturalKey or no _Removed archive).';
    END

IF (NOT EXISTS (
        SELECT 1
            FROM sys.extended_properties AS ep
            WHERE ep.class = 1
              AND ep.major_id = OBJECT_ID(N'canada.TC_Energy_NGTL_Outages')
              AND ep.minor_id = 0
              AND ep.name = N'DLP_L25_1_Corrected'
    ))
    BEGIN
        SET @Problems += N' H3 has not corrected FT-D / heat value yet (no DLP_L25_1_Corrected); the merge writes them in TJ and GJ/10^3m^3.';
    END

IF (DB_ID(N'TCEnergy') IS NULL
    OR OBJECT_ID(N'TCEnergy.arm.vw_Mako_GasDaySummary', N'V') IS NULL
    OR OBJECT_ID(N'TCEnergy.arm.vw_Mako_NgtlE6M3', N'V') IS NULL
    OR OBJECT_ID(N'TCEnergy.arm.vw_Mako_NgtlOutages', N'V') IS NULL
    OR OBJECT_ID(N'TCEnergy.arm.GdsrValue', N'U') IS NULL
    OR OBJECT_ID(N'TCEnergy.arm.DopVersion', N'U') IS NULL
    OR OBJECT_ID(N'TCEnergy.arm.ChartDay', N'U') IS NULL
    OR OBJECT_ID(N'TCEnergy.arm.GdsrField', N'U') IS NULL)
    BEGIN
        SET @Problems += N' Database TCEnergy or its arm tables / views are missing (run sql/TCEnergy/001-003).';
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
        VALUES (N'vendor.TC_Energy_Gas_Day_Summary', N'H1: hotfixes/2026-12-16_MakoTcEnergyGasDaySummary.sql'),
               (N'canada.TC_Energy_NGTL_E6M3',       N'H2: hotfixes/2026-12-16_MakoTcEnergyNgtlE6M3.sql'),
               (N'canada.TC_Energy_NGTL_Outages',    N'H3: hotfixes/2026-12-16_MakoTcEnergyNgtlOutages.sql')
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
        RAISERROR(N'H5 refused, nothing changed. This script runs at the switch, after its Mako hotfixes, not with 001-004. Any ''Invalid column name'' errors that follow are SQL Server compiling the skipped procedure; it is NOT created. Problems:%s', 16, 1, @Problems);
        SET NOEXEC ON;
    END
GO

CREATE OR ALTER PROCEDURE DLP.merge_tcenergy
    @BatchDays       INT = 500,   -- touched days per transaction
    @MaxSeconds      INT = 300,   -- stop starting new batches after this
    @LookbackMinutes INT = 60,    -- re-read window behind each Mako watermark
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
            @TableName  VARCHAR(150),
            @lo         DATETIME2(3),
            @upTo       DATETIME2(3),
            @cStamp     DATETIME2(3),
            @cDay       DATE,
            @PartDone   BIT,
            @lock       INT,
            @Batches    INT          = 0,
            @Pending    BIT          = 0;

    -- Touched days of the current part, and the current batch, each with its day stamp.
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

    -- One run at a time; a second caller skips (the run holding the lock does the same work).
    -- Session-owned, so it spans the per-batch transactions below.
    EXEC @lock = sp_getapplock @Resource = N'DLP.merge_tcenergy', @LockMode = 'Exclusive',
                               @LockOwner = 'Session', @LockTimeout = 0;

    IF (@lock < 0)
        BEGIN
            PRINT 'DLP.merge_tcenergy is already running in another session; skipped.';
            RETURN;
        END

    BEGIN TRY

    -- =================================================================================
    -- Part 1: DOP (#24) -> canada.TC_Energy_NGTL_E6M3. Base: arm.DopVersion (a new or re-stamped
    -- version changes the date's latest version). Never deletes.
    -- =================================================================================
    SET @TableName = 'canada.TC_Energy_NGTL_E6M3';
    SET @lo = NULL;
    SET @upTo = NULL;

    SELECT @lo = DATEADD(MINUTE, -@LookbackMinutes, MAX(t.dlp_last_update))
        FROM canada.TC_Energy_NGTL_E6M3 AS t;

    IF (@lo IS NULL)
        BEGIN
            SET @lo = '1900-01-01';
        END

    SELECT @upTo = MAX(v.ModifiedAtUtc)
        FROM TCEnergy.arm.DopVersion AS v;

    DELETE FROM @Days;

    INSERT INTO @Days (Day, DayStamp)
        SELECT v.ScheduledDate, MAX(v.ModifiedAtUtc)
            FROM TCEnergy.arm.DopVersion AS v
            WHERE v.ModifiedAtUtc > @lo
              AND v.ModifiedAtUtc <= @upTo
            GROUP BY v.ScheduledDate;

    SET @cStamp = '0001-01-01';
    SET @cDay = '0001-01-01';
    SET @PartDone = 0;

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
                    FROM canada.TC_Energy_NGTL_E6M3 AS t
                    WHERE t.ScheduledDate IN (
                            SELECT b.Day
                                FROM @Batch AS b
                          )
            ),
            src AS (
                SELECT v.*, b.DayStamp
                    FROM TCEnergy.arm.vw_Mako_NgtlE6M3 AS v
                        JOIN @Batch AS b
                            ON b.Day = v.ScheduledDate
            )
            MERGE INTO dst
            USING src
                ON dst.ScheduledDate = src.ScheduledDate
            WHEN MATCHED AND (dst.dlp_last_update IS NULL OR dst.dlp_last_update < src.DayStamp) THEN
                UPDATE SET
                    dst.RecordDate = @now,
                    dst.API_Log_Id = NULL,
                    dst.EgatCGD = src.EgatCGD,
                    dst.EgatCGDFT = src.EgatCGDFT,
                    dst.EgatCGDIT = src.EgatCGDIT,
                    dst.EgatNGD = src.EgatNGD,
                    dst.FoothillsSkCGD = src.FoothillsSkCGD,
                    dst.FoothillsSkCGDFT = src.FoothillsSkCGDFT,
                    dst.FoothillsSkCGDIT = src.FoothillsSkCGDIT,
                    dst.FoothillsSkNGD = src.FoothillsSkNGD,
                    dst.WgatCGD = src.WgatCGD,
                    dst.WgatCGDFT = src.WgatCGDFT,
                    dst.WgatCGDIT = src.WgatCGDIT,
                    dst.WgatNGD = src.WgatNGD,
                    dst.FoothillsBcCGD = src.FoothillsBcCGD,
                    dst.FoothillsBcCGDFT = src.FoothillsBcCGDFT,
                    dst.FoothillsBcCGDIT = src.FoothillsBcCGDIT,
                    dst.FoothillsBcNGD = src.FoothillsBcNGD,
                    dst.NedaCGD = src.NedaCGD,
                    dst.NedaCGDFT = src.NedaCGDFT,
                    dst.NedaCGDIT = src.NedaCGDIT,
                    dst.NedaNGD = src.NedaNGD,
                    dst.UsjrCGD = src.UsjrCGD,
                    dst.UsjrCGDFT = src.UsjrCGDFT,
                    dst.UsjrCGDIT = src.UsjrCGDIT,
                    dst.UsjrNGD = src.UsjrNGD,
                    dst.EgatCGDText = src.EgatCGDText,
                    dst.EgatNGDText = src.EgatNGDText,
                    dst.FoothillsSkCGDText = src.FoothillsSkCGDText,
                    dst.FoothillsSkNGDText = src.FoothillsSkNGDText,
                    dst.WgatCGDText = src.WgatCGDText,
                    dst.WgatNGDText = src.WgatNGDText,
                    dst.FoothillsBcCGDText = src.FoothillsBcCGDText,
                    dst.FoothillsBcNGDText = src.FoothillsBcNGDText,
                    dst.NedaCGDText = src.NedaCGDText,
                    dst.NedaNGDText = src.NedaNGDText,
                    dst.UsjrCGDText = src.UsjrCGDText,
                    dst.UsjrNGDText = src.UsjrNGDText,
                    dst.PublishedAt = src.PublishedAt,
                    dst.dlp_last_update = src.DayStamp,
                    dst.update_timestamp = @now,
                    dst.IsDLP = 1
            WHEN NOT MATCHED BY TARGET THEN
                INSERT (RecordDate, API_Log_Id, ScheduledDate,
                        EgatCGD, EgatCGDFT, EgatCGDIT, EgatNGD, FoothillsSkCGD, FoothillsSkCGDFT, FoothillsSkCGDIT, FoothillsSkNGD,
                        WgatCGD, WgatCGDFT, WgatCGDIT, WgatNGD, FoothillsBcCGD, FoothillsBcCGDFT, FoothillsBcCGDIT, FoothillsBcNGD,
                        NedaCGD, NedaCGDFT, NedaCGDIT, NedaNGD, UsjrCGD, UsjrCGDFT, UsjrCGDIT, UsjrNGD,
                        EgatCGDText, EgatNGDText, FoothillsSkCGDText, FoothillsSkNGDText, WgatCGDText, WgatNGDText,
                        FoothillsBcCGDText, FoothillsBcNGDText, NedaCGDText, NedaNGDText, UsjrCGDText, UsjrNGDText,
                        PublishedAt, dlp_last_update, update_timestamp, IsDLP)
                VALUES (@now, NULL, src.ScheduledDate,
                        src.EgatCGD, src.EgatCGDFT, src.EgatCGDIT, src.EgatNGD, src.FoothillsSkCGD, src.FoothillsSkCGDFT, src.FoothillsSkCGDIT, src.FoothillsSkNGD,
                        src.WgatCGD, src.WgatCGDFT, src.WgatCGDIT, src.WgatNGD, src.FoothillsBcCGD, src.FoothillsBcCGDFT, src.FoothillsBcCGDIT, src.FoothillsBcNGD,
                        src.NedaCGD, src.NedaCGDFT, src.NedaCGDIT, src.NedaNGD, src.UsjrCGD, src.UsjrCGDFT, src.UsjrCGDIT, src.UsjrNGD,
                        src.EgatCGDText, src.EgatNGDText, src.FoothillsSkCGDText, src.FoothillsSkNGDText, src.WgatCGDText, src.WgatNGDText,
                        src.FoothillsBcCGDText, src.FoothillsBcNGDText, src.NedaCGDText, src.NedaNGDText, src.UsjrCGDText, src.UsjrNGDText,
                        src.PublishedAt, src.DayStamp, @now, 1)
            OUTPUT $action INTO @MergeResults (Action);

            EXEC conduit.usp_Log_Loader_Results @LoaderName, @TableName, @MergeResults;

            COMMIT TRANSACTION;

            SELECT TOP (1) @cStamp = b.DayStamp,
                           @cDay = b.Day
                FROM @Batch AS b
                ORDER BY b.DayStamp DESC, b.Day DESC;

            SET @Batches += 1;
        END

    IF (@PartDone = 0)
        BEGIN
            SET @Pending = 1;
        END

    -- =================================================================================
    -- Part 2: chart (#25) -> canada.TC_Energy_NGTL_Outages. Base: arm.ChartDay (one row per day,
    -- so the day stamp is the row's own stamp). A tombstone (horizon shrink only) deletes.
    -- =================================================================================
    SET @TableName = 'canada.TC_Energy_NGTL_Outages';
    SET @lo = NULL;
    SET @upTo = NULL;

    SELECT @lo = DATEADD(MINUTE, -@LookbackMinutes, MAX(t.dlp_last_update))
        FROM canada.TC_Energy_NGTL_Outages AS t;

    IF (@lo IS NULL)
        BEGIN
            SET @lo = '1900-01-01';
        END

    SELECT @upTo = MAX(c.ModifiedAtUtc)
        FROM TCEnergy.arm.ChartDay AS c;

    DELETE FROM @Days;

    INSERT INTO @Days (Day, DayStamp)
        SELECT c.GasDay, c.ModifiedAtUtc
            FROM TCEnergy.arm.ChartDay AS c
            WHERE c.ModifiedAtUtc > @lo
              AND c.ModifiedAtUtc <= @upTo;

    SET @cStamp = '0001-01-01';
    SET @cDay = '0001-01-01';
    SET @PartDone = 0;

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
                    FROM canada.TC_Energy_NGTL_Outages AS t
                    WHERE t.GasDay IN (
                            SELECT b.Day
                                FROM @Batch AS b
                          )
            ),
            src AS (
                SELECT v.*, b.DayStamp
                    FROM TCEnergy.arm.vw_Mako_NgtlOutages AS v
                        JOIN @Batch AS b
                            ON b.Day = v.GasDay
            )
            MERGE INTO dst
            USING src
                ON dst.GasDay = src.GasDay
            WHEN MATCHED AND src.IsDeleted = 1 THEN
                DELETE
            WHEN MATCHED AND src.IsDeleted = 0
                         AND (dst.dlp_last_update IS NULL OR dst.dlp_last_update < src.DayStamp) THEN
                UPDATE SET
                    dst.RecordDate = @now,
                    dst.API_Log_Id = NULL,
                    dst.USJRActualFlow = src.USJRActualFlow,
                    dst.USJRBaseCapability = src.USJRBaseCapability,
                    dst.USJROutageCapability = src.USJROutageCapability,
                    dst.USJRImpact = src.USJRImpact,
                    dst.USJROutageDescription = src.USJROutageDescription,
                    dst.USJRAssumedHeatValue = src.USJRAssumedHeatValue,
                    dst.ABBCFTD = src.ABBCFTD,
                    dst.ABBCActualFlow = src.ABBCActualFlow,
                    dst.ABBCBaseCapability = src.ABBCBaseCapability,
                    dst.ABBCOutageCapability = src.ABBCOutageCapability,
                    dst.ABBCImpact = src.ABBCImpact,
                    dst.ABBCOutageDescription = src.ABBCOutageDescription,
                    dst.ABBCAssumedHeatValue = src.ABBCAssumedHeatValue,
                    dst.EGATFTD = src.EGATFTD,
                    dst.EGATActualFlow = src.EGATActualFlow,
                    dst.EGATBaseCapability = src.EGATBaseCapability,
                    dst.EGATOutageCapability = src.EGATOutageCapability,
                    dst.EGATImpact = src.EGATImpact,
                    dst.EGATOutageDescription = src.EGATOutageDescription,
                    dst.EGATAssumedHeatValue = src.EGATAssumedHeatValue,
                    dst.OSDAActualFlow = src.OSDAActualFlow,
                    dst.OSDABaseCapability = src.OSDABaseCapability,
                    dst.OSDAOutageCapability = src.OSDAOutageCapability,
                    dst.OSDAImpact = src.OSDAImpact,
                    dst.OSDAOutageDescription = src.OSDAOutageDescription,
                    dst.OSDAAssumedHeatValue = src.OSDAAssumedHeatValue,
                    dst.dlp_last_update = src.DayStamp,
                    dst.update_timestamp = @now,
                    dst.IsDLP = 1
            WHEN NOT MATCHED BY TARGET AND src.IsDeleted = 0 THEN
                INSERT (RecordDate, API_Log_Id, GasDay,
                        USJRActualFlow, USJRBaseCapability, USJROutageCapability, USJRImpact, USJROutageDescription, USJRAssumedHeatValue,
                        ABBCFTD, ABBCActualFlow, ABBCBaseCapability, ABBCOutageCapability, ABBCImpact, ABBCOutageDescription, ABBCAssumedHeatValue,
                        EGATFTD, EGATActualFlow, EGATBaseCapability, EGATOutageCapability, EGATImpact, EGATOutageDescription, EGATAssumedHeatValue,
                        OSDAActualFlow, OSDABaseCapability, OSDAOutageCapability, OSDAImpact, OSDAOutageDescription, OSDAAssumedHeatValue,
                        dlp_last_update, update_timestamp, IsDLP)
                VALUES (@now, NULL, src.GasDay,
                        src.USJRActualFlow, src.USJRBaseCapability, src.USJROutageCapability, src.USJRImpact, src.USJROutageDescription, src.USJRAssumedHeatValue,
                        src.ABBCFTD, src.ABBCActualFlow, src.ABBCBaseCapability, src.ABBCOutageCapability, src.ABBCImpact, src.ABBCOutageDescription, src.ABBCAssumedHeatValue,
                        src.EGATFTD, src.EGATActualFlow, src.EGATBaseCapability, src.EGATOutageCapability, src.EGATImpact, src.EGATOutageDescription, src.EGATAssumedHeatValue,
                        src.OSDAActualFlow, src.OSDABaseCapability, src.OSDAOutageCapability, src.OSDAImpact, src.OSDAOutageDescription, src.OSDAAssumedHeatValue,
                        src.DayStamp, @now, 1)
            OUTPUT $action INTO @MergeResults (Action);

            EXEC conduit.usp_Log_Loader_Results @LoaderName, @TableName, @MergeResults;

            COMMIT TRANSACTION;

            SELECT TOP (1) @cStamp = b.DayStamp,
                           @cDay = b.Day
                FROM @Batch AS b
                ORDER BY b.DayStamp DESC, b.Day DESC;

            SET @Batches += 1;
        END

    IF (@PartDone = 0)
        BEGIN
            SET @Pending = 1;
        END

    -- =================================================================================
    -- Part 3: GDSR (#16) -> vendor.TC_Energy_Gas_Day_Summary. Base: arm.GdsrValue; the day stamp
    -- is the day's greatest value-row stamp. Deletes only within the batch's days and the mapped
    -- categories.
    -- =================================================================================
    SET @TableName = 'vendor.TC_Energy_Gas_Day_Summary';
    SET @lo = NULL;
    SET @upTo = NULL;

    SELECT @lo = DATEADD(MINUTE, -@LookbackMinutes, MAX(t.dlp_last_update))
        FROM vendor.TC_Energy_Gas_Day_Summary AS t;

    IF (@lo IS NULL)
        BEGIN
            SET @lo = '1900-01-01';
        END

    SELECT @upTo = MAX(v.ModifiedAtUtc)
        FROM TCEnergy.arm.GdsrValue AS v;

    DELETE FROM @Days;

    INSERT INTO @Days (Day, DayStamp)
        SELECT v.GasDay, MAX(v.ModifiedAtUtc)
            FROM TCEnergy.arm.GdsrValue AS v
            WHERE v.ModifiedAtUtc > @lo
              AND v.ModifiedAtUtc <= @upTo
            GROUP BY v.GasDay;

    SET @cStamp = '0001-01-01';
    SET @cDay = '0001-01-01';
    SET @PartDone = 0;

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

            -- The target is confined to the batch's days AND the mapped categories, so NOT MATCHED
            -- BY SOURCE can never delete another day or an unmapped category.
            WITH dst AS (
                SELECT t.*
                    FROM vendor.TC_Energy_Gas_Day_Summary AS t
                    WHERE t.ReportDate IN (
                            SELECT b.Day
                                FROM @Batch AS b
                          )
                      AND t.Category IN (
                            SELECT f.MakoCategory
                                FROM TCEnergy.arm.GdsrField AS f
                                WHERE f.MakoCategory IS NOT NULL
                          )
            ),
            src AS (
                SELECT v.ReportDate, v.[Group], v.Category, v.Value, v.IsLegacySignConvention, b.DayStamp
                    FROM TCEnergy.arm.vw_Mako_GasDaySummary AS v
                        JOIN @Batch AS b
                            ON b.Day = v.ReportDate
            )
            MERGE INTO dst
            USING src
                ON  dst.ReportDate = src.ReportDate
                AND dst.[Group] = src.[Group]
                AND dst.Category = src.Category
            WHEN MATCHED AND (dst.dlp_last_update IS NULL OR dst.dlp_last_update < src.DayStamp) THEN
                UPDATE SET
                    dst.RecordDate = @now,
                    dst.API_Log_Id = NULL,
                    dst.Value = src.Value,
                    dst.IsLegacySignConvention = src.IsLegacySignConvention,
                    dst.dlp_last_update = src.DayStamp,
                    dst.update_timestamp = @now,
                    dst.IsDLP = 1
            WHEN NOT MATCHED BY TARGET THEN
                INSERT (API_Log_Id, ReportDate, RecordDate, [Group], Category, Value, IsLegacySignConvention,
                        dlp_last_update, update_timestamp, IsDLP)
                VALUES (NULL, src.ReportDate, @now, src.[Group], src.Category, src.Value, src.IsLegacySignConvention,
                        src.DayStamp, @now, 1)
            WHEN NOT MATCHED BY SOURCE THEN
                DELETE
            OUTPUT $action INTO @MergeResults (Action);

            EXEC conduit.usp_Log_Loader_Results @LoaderName, @TableName, @MergeResults;

            COMMIT TRANSACTION;

            SELECT TOP (1) @cStamp = b.DayStamp,
                           @cDay = b.Day
                FROM @Batch AS b
                ORDER BY b.DayStamp DESC, b.Day DESC;

            SET @Batches += 1;
        END

    IF (@PartDone = 0)
        BEGIN
            SET @Pending = 1;
        END

    EXEC sp_releaseapplock @Resource = N'DLP.merge_tcenergy', @LockOwner = 'Session';

    IF (@Pending = 0)
        BEGIN
            SET @CaughtUp = 1;
            PRINT CONCAT('DLP.merge_tcenergy: caught up (', @Batches, ' batch(es)).');
        END
    ELSE
        BEGIN
            SET @CaughtUp = 0;
            PRINT CONCAT('DLP.merge_tcenergy: NOT caught up - the ', @MaxSeconds, ' s budget ran out after ', @Batches,
                         ' batch(es). The next run resumes from the watermark.');
        END

    END TRY
    BEGIN CATCH
        -- Roll back first (with XACT_ABORT ON the transaction is doomed), release the lock, then
        -- re-raise to the caller: the chain logs it as this step's failure.
        IF (XACT_STATE() <> 0)
            BEGIN
                ROLLBACK TRANSACTION;
            END

        IF (APPLOCK_MODE('public', N'DLP.merge_tcenergy', 'Session') <> 'NoLock')
            BEGIN
                EXEC sp_releaseapplock @Resource = N'DLP.merge_tcenergy', @LockOwner = 'Session';
            END;

        THROW;
    END CATCH
END;
GO

-- -------------------------------------------------------------------------------------
-- Grant post-check (uniform across the TCEnergy hotfixes, §9.7).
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
        SET @Msg = CONCAT(N'H5 GRANT POST-CHECK FAILED: ', @MissingGrants, N'. Restore the grants; the WCSB dashboard is cut off.');
        THROW 51729, @Msg, 1;
    END
ELSE
    BEGIN
        PRINT N'H5: DLP.merge_tcenergy in place; WCSB dashboard grants intact.';
    END
GO

SET NOEXEC OFF;
GO
