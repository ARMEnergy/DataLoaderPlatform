USE [Mako];
GO

-- =====================================================================================
-- Gaslytics H5 - Mako: one-time ghost sweep of the rebuilt V1 (design §8.4 step 3)  ⚠ DELETES
--
-- WHERE IT RUNS    ARMH-OPSDB01 / Mako (reads Gaslytics.arm read-only). 🔒 PROD write: owner
--                  only. Resumable; each month is its own transaction.
-- ORDER (§9)       Step 8.7, after the catch-up merge has printed "caught up".
--
-- WHY  V1 was rebuilt from V1 snapshots and from V2, so it inherits rows the vendor deleted
--   upstream that arm never held: V2's ghosts (D12, e.g. six pipeline-337 rows of 2026-12-10)
--   and snapshot leftovers. The merge deletes only what arm tombstones, so these need one sweep.
--
-- WHAT IT CHANGES  For every (flowDate, dateFrequency) scope for which arm holds live rows,
--   it DELETEs the V1 rows whose G2 key has no live arm row. Scopes arm does not hold - every
--   day before VendorMin (V1's 2021-06-15..2021-12-15 Daily history, and anything older the
--   vendor no longer serves) - are never touched.
-- GUARDS
--   * Refuses unless the merge has caught up: no LIVE arm row is stamped after V1's
--     MAX(dlp_last_update) (§8.5 H5). Takes the DLP.merge_gaslytics applock for the whole
--     run, so the merge cannot run concurrently (the scheduled step skips meanwhile).
--   * Per scope: deletes only if ghosts <= @MaxDeleteFraction (2%) of the scope's V1 rows.
--     Larger scopes are SKIPPED and listed (e.g. a day arm holds only THR rows for) - decide
--     on those by hand, or re-run with a larger fraction for that month.
--   * Per month: rolls back if the delete removes noticeably more than it counted (arm
--     changed underneath); re-run.
--   * Every deleted row is first copied to vendor.Gaslytics_Pipeline_Flows_GhostSwept.
-- REVERT  Re-insert from vendor.Gaslytics_Pipeline_Flows_GhostSwept (all of V1's columns,
--   except Id: let the IDENTITY assign new ones). Drop that table once the sweep is verified.
-- =====================================================================================

SET NOCOUNT ON;
GO

-- -------------------------------------------------------------------------------------
-- Preconditions, and the merge applock (session-owned; held until the end).
-- -------------------------------------------------------------------------------------
DECLARE @Problems NVARCHAR(2000) = N'',
        @Lock     INT,
        @wm       DATETIME2(3);

IF (COL_LENGTH(N'vendor.Gaslytics_Pipeline_Flows', N'dlp_last_update') IS NULL
    OR OBJECT_ID(N'vendor.Gaslytics_Pipeline_Flows_Old', N'U') IS NULL)
    BEGIN
        SET @Problems += N' V1 is not the rebuilt table (run H2b first).';
    END

IF (OBJECT_ID(N'Gaslytics.arm.PipelineFlows', N'U') IS NULL)
    BEGIN
        SET @Problems += N' Gaslytics.arm.PipelineFlows does not exist.';
    END

IF (@Problems = N'')
    BEGIN
        EXEC @Lock = sp_getapplock @Resource = N'DLP.merge_gaslytics', @LockMode = 'Exclusive',
                                   @LockOwner = 'Session', @LockTimeout = 0;

        IF (@Lock < 0)
            BEGIN
                SET @Problems += N' DLP.merge_gaslytics is running in another session; wait for it to finish.';
            END
    END

IF (@Problems = N'')
    BEGIN
        SELECT @wm = MAX(v.dlp_last_update)
            FROM vendor.Gaslytics_Pipeline_Flows AS v;

        IF (@wm IS NULL)
            BEGIN
                SET @Problems += N' The merge has never written V1 (no dlp_last_update); run the catch-up first.';
            END
        ELSE IF (EXISTS (
                SELECT 1
                    FROM Gaslytics.arm.PipelineFlows AS a
                    WHERE a.ModifiedAtUtc > @wm
                      AND a.IsDeleted = 0
            ))
            BEGIN
                SET @Problems += CONCAT(N' The merge has not caught up: live arm rows are stamped after V1''s watermark ',
                                        CONVERT(CHAR(23), @wm, 121), N'. Run EXEC Mako.DLP.merge_gaslytics until it prints "caught up".');
            END
    END

IF (@Problems <> N'')
    BEGIN
        IF (APPLOCK_MODE(N'public', N'DLP.merge_gaslytics', N'Session') <> N'NoLock')
            BEGIN
                EXEC sp_releaseapplock @Resource = N'DLP.merge_gaslytics', @LockOwner = 'Session';
            END

        RAISERROR(N'H5 refused, nothing deleted:%s', 16, 1, @Problems);
        SET NOEXEC ON;
    END
GO

IF (OBJECT_ID(N'vendor.Gaslytics_Pipeline_Flows_GhostSwept', N'U') IS NULL)
    BEGIN
        -- V1's columns in V1's order, plus when the row was swept. The UNION ALL is
        -- deliberate: a SELECT ... INTO from a UNION does not inherit V1's IDENTITY on Id, so
        -- the OUTPUT ... INTO below can store the original Id values.
        SELECT v.*, CAST(NULL AS DATETIME2(3)) AS SweptAtUtc
            INTO vendor.Gaslytics_Pipeline_Flows_GhostSwept
            FROM vendor.Gaslytics_Pipeline_Flows AS v
            WHERE 1 = 0
        UNION ALL
        SELECT v.*, CAST(NULL AS DATETIME2(3)) AS SweptAtUtc
            FROM vendor.Gaslytics_Pipeline_Flows AS v
            WHERE 1 = 0;
    END
GO

-- -------------------------------------------------------------------------------------
-- The sweep, one month per transaction.
-- -------------------------------------------------------------------------------------
SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @MaxDeleteFraction DECIMAL(9,6) = 0.02,   -- per scope: ghosts / V1 rows above this are skipped
        @MaxMinutes        INT          = NULL;   -- stop starting new months after this; NULL = no limit

DECLARE @Started      DATETIME2(0) = SYSDATETIME(),
        @First        DATE,
        @Last         DATE,
        @Month        DATE,
        @MonthEnd     DATE,
        @Counted      BIGINT,
        @Deleted      BIGINT,
        @TotalDeleted BIGINT       = 0,
        @TotalSkipped INT          = 0,
        @Skipped      NVARCHAR(1000),
        @Msg          NVARCHAR(2048);

DECLARE @Scopes TABLE
(
    flowDate      DATE          NOT NULL,
    dateFrequency NVARCHAR(150) NOT NULL,
    ArmLive       BIGINT        NOT NULL,
    MakoRows      BIGINT        NOT NULL DEFAULT (0),
    Ghosts        BIGINT        NOT NULL DEFAULT (0),
    Eligible      BIT           NOT NULL DEFAULT (0),
    PRIMARY KEY (flowDate, dateFrequency)
);

BEGIN TRY
    SELECT @First = MIN(a.FlowDate)
        FROM Gaslytics.arm.PipelineFlows AS a;

    SELECT @Last = MAX(a.FlowDate)
        FROM Gaslytics.arm.PipelineFlows AS a;

    SET @Month = DATEFROMPARTS(YEAR(@First), MONTH(@First), 1);

    WHILE (@Month <= @Last
           AND (@MaxMinutes IS NULL OR DATEDIFF(MINUTE, @Started, SYSDATETIME()) < @MaxMinutes))
        BEGIN
            SET @MonthEnd = DATEADD(MONTH, 1, @Month);

            DELETE FROM @Scopes;

            -- Scopes arm holds (live rows).
            INSERT INTO @Scopes (flowDate, dateFrequency, ArmLive)
                SELECT a.FlowDate, a.DateFrequency, COUNT_BIG(*)
                    FROM Gaslytics.arm.PipelineFlows AS a
                    WHERE a.FlowDate >= @Month
                      AND a.FlowDate < @MonthEnd
                      AND a.IsDeleted = 0
                    GROUP BY a.FlowDate, a.DateFrequency;

            -- V1 rows and ghosts per scope.
            UPDATE s
                SET s.MakoRows = m.MakoRows,
                    s.Ghosts = m.Ghosts
                FROM @Scopes AS s
                    JOIN (
                        SELECT v.flowDate,
                               v.dateFrequency,
                               COUNT_BIG(*) AS MakoRows,
                               SUM(CASE WHEN a.FlowDate IS NULL THEN CAST(1 AS BIGINT) ELSE 0 END) AS Ghosts
                            FROM vendor.Gaslytics_Pipeline_Flows AS v
                                LEFT JOIN Gaslytics.arm.PipelineFlows AS a
                                    ON  a.FlowDate = v.flowDate
                                    AND a.DateFrequency = v.dateFrequency
                                    AND a.NominationCycle = v.nominationCycle
                                    AND a.PipelineId = v.pipelineId
                                    AND a.ComponentPointId = v.componentPointId
                                    AND a.LocationTypeCode = v.locationTypeCode
                                    AND a.IsDeleted = 0
                            WHERE v.flowDate >= @Month
                              AND v.flowDate < @MonthEnd
                            GROUP BY v.flowDate, v.dateFrequency
                    ) AS m
                        ON  m.flowDate = s.flowDate
                        AND m.dateFrequency = s.dateFrequency;

            UPDATE @Scopes
                SET Eligible = 1
                WHERE Ghosts > 0
                  AND Ghosts <= @MaxDeleteFraction * MakoRows;

            SET @Skipped = NULL;

            SELECT @Skipped = STRING_AGG(CONCAT(CONVERT(CHAR(10), x.flowDate, 23), N' ', x.dateFrequency, N' ', x.Ghosts, N'/', x.MakoRows), N'; ')
                FROM (
                    SELECT TOP (10) s.flowDate, s.dateFrequency, s.Ghosts, s.MakoRows
                        FROM @Scopes AS s
                        WHERE s.Ghosts > 0
                          AND s.Eligible = 0
                        ORDER BY s.flowDate, s.dateFrequency
                ) AS x;

            SELECT @TotalSkipped += COUNT(*)
                FROM @Scopes AS s
                WHERE s.Ghosts > 0
                  AND s.Eligible = 0;

            SELECT @Counted = ISNULL(SUM(s.Ghosts), 0)
                FROM @Scopes AS s
                WHERE s.Eligible = 1;

            SET @Deleted = 0;

            IF (@Counted > 0)
                BEGIN
                    BEGIN TRANSACTION;

                    DELETE v
                        OUTPUT deleted.*, SYSUTCDATETIME()
                            INTO vendor.Gaslytics_Pipeline_Flows_GhostSwept
                        FROM vendor.Gaslytics_Pipeline_Flows AS v
                            JOIN @Scopes AS s
                                ON  s.flowDate = v.flowDate
                                AND s.dateFrequency = v.dateFrequency
                                AND s.Eligible = 1
                        WHERE NOT EXISTS (
                                SELECT 1
                                    FROM Gaslytics.arm.PipelineFlows AS a
                                    WHERE a.FlowDate = v.flowDate
                                      AND a.DateFrequency = v.dateFrequency
                                      AND a.NominationCycle = v.nominationCycle
                                      AND a.PipelineId = v.pipelineId
                                      AND a.ComponentPointId = v.componentPointId
                                      AND a.LocationTypeCode = v.locationTypeCode
                                      AND a.IsDeleted = 0
                              );

                    SET @Deleted = @@ROWCOUNT;

                    IF (@Deleted > @Counted * 1.1 + 100)
                        BEGIN
                            ROLLBACK TRANSACTION;
                            SET @Msg = CONCAT(N'H5: month ', CONVERT(CHAR(7), @Month, 23), N' would delete ', @Deleted, N' row(s) but counted ',
                                              @Counted, N'; arm changed during the sweep. Rolled back; re-run.');
                            THROW 51650, @Msg, 1;
                        END

                    COMMIT TRANSACTION;
                END

            SET @TotalDeleted += @Deleted;

            IF (@Deleted > 0 OR @Skipped IS NOT NULL)
                BEGIN
                    SET @Msg = CONCAT(N'H5: ', CONVERT(CHAR(7), @Month, 23), N' deleted ', @Deleted, N' ghost row(s)',
                                      CASE WHEN @Skipped IS NOT NULL THEN CONCAT(N'; SKIPPED scopes (ghosts/V1 rows): ', @Skipped) ELSE N'' END, N'.');
                    RAISERROR(@Msg, 0, 1) WITH NOWAIT;
                END

            SET @Month = @MonthEnd;
        END

    IF (@Month > @Last)
        BEGIN
            IF (OBJECT_ID(N'vendor.Gaslytics_Pipeline_Flows_BuildEvent', N'U') IS NOT NULL)
                BEGIN
                    DELETE FROM vendor.Gaslytics_Pipeline_Flows_BuildEvent
                        WHERE EventName = 'GHOST_SWEEP';

                    INSERT INTO vendor.Gaslytics_Pipeline_Flows_BuildEvent (EventName, Detail)
                        VALUES ('GHOST_SWEEP', CONCAT(N'Swept ', CONVERT(CHAR(10), @First, 23), N'..', CONVERT(CHAR(10), @Last, 23), N' in the final run: ',
                                                      @TotalDeleted, N' row(s) deleted, ', @TotalSkipped, N' scope(s) skipped.'));
                END

            PRINT CONCAT(N'H5: COMPLETE. ', @TotalDeleted, N' ghost row(s) deleted in this run; ', @TotalSkipped, N' scope(s) skipped (listed above).');
        END
    ELSE
        BEGIN
            PRINT CONCAT(N'H5: stopped at the ', @MaxMinutes, N'-minute budget before ', CONVERT(CHAR(7), @Month, 23), N'; re-run to resume (swept months find nothing).');
        END
END TRY
BEGIN CATCH
    DECLARE @Err NVARCHAR(2048) = CONCAT(N'H5 FAILED (Msg ', ERROR_NUMBER(), N'): ', ERROR_MESSAGE());

    IF (XACT_STATE() <> 0)
        BEGIN
            ROLLBACK TRANSACTION;
        END

    IF (APPLOCK_MODE(N'public', N'DLP.merge_gaslytics', N'Session') <> N'NoLock')
        BEGIN
            EXEC sp_releaseapplock @Resource = N'DLP.merge_gaslytics', @LockOwner = 'Session';
        END

    RAISERROR(N'%s', 16, 1, @Err);
    SET NOEXEC ON;
END CATCH
GO

-- -------------------------------------------------------------------------------------
-- Release the merge applock.
-- -------------------------------------------------------------------------------------
IF (APPLOCK_MODE(N'public', N'DLP.merge_gaslytics', N'Session') <> N'NoLock')
    BEGIN
        EXEC sp_releaseapplock @Resource = N'DLP.merge_gaslytics', @LockOwner = 'Session';
    END
GO

SET NOEXEC OFF;
GO
