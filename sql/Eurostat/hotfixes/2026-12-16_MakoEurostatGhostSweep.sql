USE [Mako];
GO

-- =====================================================================================
-- Eurostat H5 - Mako: one-time ghost sweep of the four in-place tables (design §9.4, §9.5 H5,
-- E4, D4)                                                                       ⚠ DELETES
--
-- WHERE IT RUNS    ARMH-OPSDB01 / Mako (reads Eurostat.arm read-only). 🔒 PROD write: owner
--                  only. Resumable; each table-year is its own transaction.
-- ORDER (§10)      Step 8, the last part of the switch: after API_Info 37-41 are inactive, the
--                  catch-up merge has printed "caught up" and the step is Enabled = 1.
--
-- WHY  The legacy never deleted (D4), so the tables hold rows Eurostat stopped publishing
--   before arm existed - e.g. the ~350 nrg_cb_gasm rows such as AT FC_IND 2026-10 (API §11.4).
--   They have no arm tombstone, so the merge never deletes them; this sweep does, once.
--   nrg_chdd_m needs none: H2 rebuilt it from arm.
--
-- WHAT IT CHANGES  For ESTAT.nrg_cb_gasm, nrg_cb_pem, nrg_ti_gasm, nrg_te_gasm: every Mako row
--   whose code key has no LIVE arm row (any period) is first copied to ESTAT.<table>_Removed
--   (RemovedReason 'Ghost', created by H1) and then deleted, one TimeYear per transaction.
-- GUARDS
--   * Refuses unless H1 has run (UX_<table>_NaturalKey, the _Removed archive with the table's
--     columns + 2) and the merge has CAUGHT UP: each table has a dlp_last_update and no
--     LIVE arm row is stamped after it (§9.5 H5; live rows only, because a trailing tombstone
--     leaves no Mako row to carry its stamp). Takes the DLP.merge_eurostat applock for the
--     whole run, so the merge cannot run concurrently (the scheduled step skips meanwhile).
--   * Per table: refuses (that table is SKIPPED and listed) when its ghosts exceed
--     @MaxDeleteFraction (2%) of its rows - decide by hand, or raise it for that table.
--   * Per year: rolls back if the delete removes noticeably more than it counted.
--   Counts are printed through variables (the Msg 1046 lesson: no subquery in PRINT).
-- REVERT  Re-insert from ESTAT.<table>_Removed WHERE RemovedReason = 'Ghost' (all columns but
--   RemovedAtUtc / RemovedReason; SET IDENTITY_INSERT ON to keep their Ids).
-- =====================================================================================

SET NOCOUNT ON;
GO

-- -------------------------------------------------------------------------------------
-- Preconditions, and the merge applock (session-owned; held until the end).
-- -------------------------------------------------------------------------------------
DECLARE @Problems NVARCHAR(4000) = N'',
        @Bad      NVARCHAR(MAX),
        @Lock     INT,
        @Behind   NVARCHAR(1000);

IF ((
        SELECT COUNT(*)
            FROM sys.indexes AS i
            WHERE i.is_unique = 1
              AND ((i.object_id = OBJECT_ID(N'ESTAT.nrg_cb_gasm') AND i.name = N'UX_nrg_cb_gasm_NaturalKey')
                OR (i.object_id = OBJECT_ID(N'ESTAT.nrg_cb_pem') AND i.name = N'UX_nrg_cb_pem_NaturalKey')
                OR (i.object_id = OBJECT_ID(N'ESTAT.nrg_ti_gasm') AND i.name = N'UX_nrg_ti_gasm_NaturalKey')
                OR (i.object_id = OBJECT_ID(N'ESTAT.nrg_te_gasm') AND i.name = N'UX_nrg_te_gasm_NaturalKey'))
    ) <> 4)
    BEGIN
        SET @Problems += N' Not every table carries UX_<table>_NaturalKey (run H1 first).';
    END

SELECT @Bad = STRING_AGG(x.TableName, N', ')
    FROM (
        VALUES (N'ESTAT.nrg_cb_gasm'), (N'ESTAT.nrg_cb_pem'), (N'ESTAT.nrg_ti_gasm'), (N'ESTAT.nrg_te_gasm')
    ) AS x (TableName)
        CROSS APPLY (
            SELECT COUNT(*) AS N
                FROM sys.columns AS c
                WHERE c.object_id = OBJECT_ID(x.TableName)
        ) AS b
        CROSS APPLY (
            SELECT COUNT(*) AS N
                FROM sys.columns AS c
                WHERE c.object_id = OBJECT_ID(x.TableName + N'_Removed')
        ) AS r
    WHERE r.N <> b.N + 2;

IF (@Bad IS NOT NULL)
    BEGIN
        SET @Problems += CONCAT(N' The _Removed archive is missing or misshapen for: ', @Bad, N' (H1 creates it).');
    END

IF (DB_ID(N'Eurostat') IS NULL
    OR OBJECT_ID(N'Eurostat.arm.nrg_cb_gasm', N'U') IS NULL
    OR OBJECT_ID(N'Eurostat.arm.nrg_cb_pem', N'U') IS NULL
    OR OBJECT_ID(N'Eurostat.arm.nrg_ti_gasm', N'U') IS NULL
    OR OBJECT_ID(N'Eurostat.arm.nrg_te_gasm', N'U') IS NULL)
    BEGIN
        SET @Problems += N' Database Eurostat or its arm tables are missing.';
    END

IF (@Problems = N'')
    BEGIN
        EXEC @Lock = sp_getapplock @Resource = N'DLP.merge_eurostat', @LockMode = 'Exclusive',
                                   @LockOwner = 'Session', @LockTimeout = 0;

        IF (@Lock < 0)
            BEGIN
                SET @Problems += N' DLP.merge_eurostat is running in another session; wait for it to finish.';
            END
    END

-- Caught up: per table, a watermark exists and no LIVE arm row is stamped after it.
IF (@Problems = N'')
    BEGIN
        EXEC sp_executesql
            N'SELECT @x = STRING_AGG(w.TableName, N'', '')
                  FROM (
                      SELECT N''nrg_cb_gasm'' AS TableName
                          WHERE NOT EXISTS (
                                  SELECT 1
                                      FROM ESTAT.nrg_cb_gasm AS m
                                      WHERE m.dlp_last_update IS NOT NULL
                                )
                             OR EXISTS (
                                  SELECT 1
                                      FROM Eurostat.arm.nrg_cb_gasm AS a
                                      WHERE a.IsDeleted = 0
                                        AND a.ModifiedAtUtc > (
                                                SELECT MAX(m.dlp_last_update)
                                                    FROM ESTAT.nrg_cb_gasm AS m
                                            )
                                )
                      UNION ALL
                      SELECT N''nrg_cb_pem''
                          WHERE NOT EXISTS (
                                  SELECT 1
                                      FROM ESTAT.nrg_cb_pem AS m
                                      WHERE m.dlp_last_update IS NOT NULL
                                )
                             OR EXISTS (
                                  SELECT 1
                                      FROM Eurostat.arm.nrg_cb_pem AS a
                                      WHERE a.IsDeleted = 0
                                        AND a.ModifiedAtUtc > (
                                                SELECT MAX(m.dlp_last_update)
                                                    FROM ESTAT.nrg_cb_pem AS m
                                            )
                                )
                      UNION ALL
                      SELECT N''nrg_ti_gasm''
                          WHERE NOT EXISTS (
                                  SELECT 1
                                      FROM ESTAT.nrg_ti_gasm AS m
                                      WHERE m.dlp_last_update IS NOT NULL
                                )
                             OR EXISTS (
                                  SELECT 1
                                      FROM Eurostat.arm.nrg_ti_gasm AS a
                                      WHERE a.IsDeleted = 0
                                        AND a.ModifiedAtUtc > (
                                                SELECT MAX(m.dlp_last_update)
                                                    FROM ESTAT.nrg_ti_gasm AS m
                                            )
                                )
                      UNION ALL
                      SELECT N''nrg_te_gasm''
                          WHERE NOT EXISTS (
                                  SELECT 1
                                      FROM ESTAT.nrg_te_gasm AS m
                                      WHERE m.dlp_last_update IS NOT NULL
                                )
                             OR EXISTS (
                                  SELECT 1
                                      FROM Eurostat.arm.nrg_te_gasm AS a
                                      WHERE a.IsDeleted = 0
                                        AND a.ModifiedAtUtc > (
                                                SELECT MAX(m.dlp_last_update)
                                                    FROM ESTAT.nrg_te_gasm AS m
                                            )
                                )
                  ) AS w;',
            N'@x NVARCHAR(1000) OUTPUT',
            @x = @Behind OUTPUT;

        IF (@Behind IS NOT NULL)
            BEGIN
                SET @Problems += CONCAT(N' The merge has not caught up on: ', @Behind,
                                        N'. Run EXEC Mako.DLP.merge_eurostat @MaxSeconds = 7200; until it prints "caught up".');
            END
    END

IF (@Problems <> N'')
    BEGIN
        IF (APPLOCK_MODE(N'public', N'DLP.merge_eurostat', N'Session') <> N'NoLock')
            BEGIN
                EXEC sp_releaseapplock @Resource = N'DLP.merge_eurostat', @LockOwner = 'Session';
            END

        RAISERROR(N'H5 refused, nothing deleted:%s', 16, 1, @Problems);
        SET NOEXEC ON;
    END
ELSE
    BEGIN
        PRINT N'H5: pre-checks passed; sweeping.';
    END
GO

-- -------------------------------------------------------------------------------------
-- ESTAT.nrg_cb_gasm
-- -------------------------------------------------------------------------------------
SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @MaxDeleteFraction DECIMAL(9,6) = 0.02,   -- ghosts / table rows above this: the table is SKIPPED
        @Rows              BIGINT,
        @Ghosts            BIGINT,
        @Counted           BIGINT,
        @Deleted           BIGINT,
        @Total             BIGINT       = 0,
        @y                 INT,
        @yMax              INT,
        @Msg               NVARCHAR(2048);

BEGIN TRY
    SELECT @Rows = COUNT_BIG(*)
        FROM ESTAT.nrg_cb_gasm AS m;

    SELECT @Ghosts = COUNT_BIG(*)
        FROM ESTAT.nrg_cb_gasm AS m
        WHERE NOT EXISTS (
                SELECT 1
                    FROM Eurostat.arm.nrg_cb_gasm AS a
                    WHERE a.Freq = m.FreqCode
                      AND a.NrgBal = m.NrgBalCode
                      AND a.Siec = m.SiecCode
                      AND a.Unit = m.UnitCode
                      AND a.Geo = m.GeoCode
                      AND a.Period = DATEFROMPARTS(m.TimeYear, m.TimeMonth, 1)
                      AND a.IsDeleted = 0
              );

    IF (CAST(@Ghosts AS DECIMAL(19,2)) > @MaxDeleteFraction * @Rows)
        BEGIN
            SET @Msg = CONCAT(N'H5 nrg_cb_gasm SKIPPED: ', @Ghosts, N' ghost row(s) of ', @Rows, N' exceed ', @MaxDeleteFraction * 100,
                              N'%. Review them (rows with no live arm key) and re-run with a larger @MaxDeleteFraction for this table.');
            RAISERROR(N'%s', 10, 1, @Msg) WITH NOWAIT;
        END
    ELSE
        BEGIN
            SELECT @y = MIN(m.TimeYear),
                   @yMax = MAX(m.TimeYear)
                FROM ESTAT.nrg_cb_gasm AS m;

            WHILE (@y <= @yMax)
                BEGIN
                    SELECT @Counted = COUNT_BIG(*)
                        FROM ESTAT.nrg_cb_gasm AS m
                        WHERE m.TimeYear = @y
                          AND NOT EXISTS (
                                SELECT 1
                                    FROM Eurostat.arm.nrg_cb_gasm AS a
                                    WHERE a.Freq = m.FreqCode
                                      AND a.NrgBal = m.NrgBalCode
                                      AND a.Siec = m.SiecCode
                                      AND a.Unit = m.UnitCode
                                      AND a.Geo = m.GeoCode
                                      AND a.Period = DATEFROMPARTS(m.TimeYear, m.TimeMonth, 1)
                                      AND a.IsDeleted = 0
                              );

                    IF (@Counted > 0)
                        BEGIN
                            BEGIN TRANSACTION;

                            DELETE m
                                OUTPUT deleted.*, SYSUTCDATETIME(), 'Ghost'
                                    INTO ESTAT.nrg_cb_gasm_Removed
                                FROM ESTAT.nrg_cb_gasm AS m
                                WHERE m.TimeYear = @y
                                  AND NOT EXISTS (
                                        SELECT 1
                                            FROM Eurostat.arm.nrg_cb_gasm AS a
                                            WHERE a.Freq = m.FreqCode
                                              AND a.NrgBal = m.NrgBalCode
                                              AND a.Siec = m.SiecCode
                                              AND a.Unit = m.UnitCode
                                              AND a.Geo = m.GeoCode
                                              AND a.Period = DATEFROMPARTS(m.TimeYear, m.TimeMonth, 1)
                                              AND a.IsDeleted = 0
                                      );

                            SET @Deleted = @@ROWCOUNT;

                            IF (@Deleted > @Counted * 1.1 + 100)
                                BEGIN
                                    ROLLBACK TRANSACTION;
                                    SET @Msg = CONCAT(N'H5 nrg_cb_gasm: ', @y, N' would delete ', @Deleted, N' row(s) but counted ', @Counted,
                                                      N'; arm changed during the sweep. Rolled back; re-run.');
                                    THROW 51690, @Msg, 1;
                                END

                            COMMIT TRANSACTION;

                            SET @Total += @Deleted;
                        END

                    SET @y += 1;
                END

            SET @Msg = CONCAT(N'H5 nrg_cb_gasm: ', @Total, N' ghost row(s) archived to ESTAT.nrg_cb_gasm_Removed and deleted (', @Ghosts, N' counted).');
            RAISERROR(N'%s', 0, 1, @Msg) WITH NOWAIT;
        END
END TRY
BEGIN CATCH
    IF (XACT_STATE() <> 0)
        BEGIN
            ROLLBACK TRANSACTION;
        END

    SET @Msg = CONCAT(N'H5 nrg_cb_gasm FAILED (Msg ', ERROR_NUMBER(), N'): ', ERROR_MESSAGE());

    IF (APPLOCK_MODE(N'public', N'DLP.merge_eurostat', N'Session') <> N'NoLock')
        BEGIN
            EXEC sp_releaseapplock @Resource = N'DLP.merge_eurostat', @LockOwner = 'Session';
        END

    RAISERROR(N'%s', 16, 1, @Msg);
    SET NOEXEC ON;
END CATCH
GO

-- -------------------------------------------------------------------------------------
-- ESTAT.nrg_cb_pem
-- -------------------------------------------------------------------------------------
SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @MaxDeleteFraction DECIMAL(9,6) = 0.02,
        @Rows              BIGINT,
        @Ghosts            BIGINT,
        @Counted           BIGINT,
        @Deleted           BIGINT,
        @Total             BIGINT       = 0,
        @y                 INT,
        @yMax              INT,
        @Msg               NVARCHAR(2048);

BEGIN TRY
    SELECT @Rows = COUNT_BIG(*)
        FROM ESTAT.nrg_cb_pem AS m;

    SELECT @Ghosts = COUNT_BIG(*)
        FROM ESTAT.nrg_cb_pem AS m
        WHERE NOT EXISTS (
                SELECT 1
                    FROM Eurostat.arm.nrg_cb_pem AS a
                    WHERE a.Freq = m.FreqCode
                      AND a.Siec = m.SiecCode
                      AND a.Unit = m.UnitCode
                      AND a.Geo = m.GeoCode
                      AND a.Period = DATEFROMPARTS(m.TimeYear, m.TimeMonth, 1)
                      AND a.IsDeleted = 0
              );

    IF (CAST(@Ghosts AS DECIMAL(19,2)) > @MaxDeleteFraction * @Rows)
        BEGIN
            SET @Msg = CONCAT(N'H5 nrg_cb_pem SKIPPED: ', @Ghosts, N' ghost row(s) of ', @Rows, N' exceed ', @MaxDeleteFraction * 100,
                              N'%. Review them (rows with no live arm key) and re-run with a larger @MaxDeleteFraction for this table.');
            RAISERROR(N'%s', 10, 1, @Msg) WITH NOWAIT;
        END
    ELSE
        BEGIN
            SELECT @y = MIN(m.TimeYear),
                   @yMax = MAX(m.TimeYear)
                FROM ESTAT.nrg_cb_pem AS m;

            WHILE (@y <= @yMax)
                BEGIN
                    SELECT @Counted = COUNT_BIG(*)
                        FROM ESTAT.nrg_cb_pem AS m
                        WHERE m.TimeYear = @y
                          AND NOT EXISTS (
                                SELECT 1
                                    FROM Eurostat.arm.nrg_cb_pem AS a
                                    WHERE a.Freq = m.FreqCode
                                      AND a.Siec = m.SiecCode
                                      AND a.Unit = m.UnitCode
                                      AND a.Geo = m.GeoCode
                                      AND a.Period = DATEFROMPARTS(m.TimeYear, m.TimeMonth, 1)
                                      AND a.IsDeleted = 0
                              );

                    IF (@Counted > 0)
                        BEGIN
                            BEGIN TRANSACTION;

                            DELETE m
                                OUTPUT deleted.*, SYSUTCDATETIME(), 'Ghost'
                                    INTO ESTAT.nrg_cb_pem_Removed
                                FROM ESTAT.nrg_cb_pem AS m
                                WHERE m.TimeYear = @y
                                  AND NOT EXISTS (
                                        SELECT 1
                                            FROM Eurostat.arm.nrg_cb_pem AS a
                                            WHERE a.Freq = m.FreqCode
                                              AND a.Siec = m.SiecCode
                                              AND a.Unit = m.UnitCode
                                              AND a.Geo = m.GeoCode
                                              AND a.Period = DATEFROMPARTS(m.TimeYear, m.TimeMonth, 1)
                                              AND a.IsDeleted = 0
                                      );

                            SET @Deleted = @@ROWCOUNT;

                            IF (@Deleted > @Counted * 1.1 + 100)
                                BEGIN
                                    ROLLBACK TRANSACTION;
                                    SET @Msg = CONCAT(N'H5 nrg_cb_pem: ', @y, N' would delete ', @Deleted, N' row(s) but counted ', @Counted,
                                                      N'; arm changed during the sweep. Rolled back; re-run.');
                                    THROW 51690, @Msg, 1;
                                END

                            COMMIT TRANSACTION;

                            SET @Total += @Deleted;
                        END

                    SET @y += 1;
                END

            SET @Msg = CONCAT(N'H5 nrg_cb_pem: ', @Total, N' ghost row(s) archived to ESTAT.nrg_cb_pem_Removed and deleted (', @Ghosts, N' counted).');
            RAISERROR(N'%s', 0, 1, @Msg) WITH NOWAIT;
        END
END TRY
BEGIN CATCH
    IF (XACT_STATE() <> 0)
        BEGIN
            ROLLBACK TRANSACTION;
        END

    SET @Msg = CONCAT(N'H5 nrg_cb_pem FAILED (Msg ', ERROR_NUMBER(), N'): ', ERROR_MESSAGE());

    IF (APPLOCK_MODE(N'public', N'DLP.merge_eurostat', N'Session') <> N'NoLock')
        BEGIN
            EXEC sp_releaseapplock @Resource = N'DLP.merge_eurostat', @LockOwner = 'Session';
        END

    RAISERROR(N'%s', 16, 1, @Msg);
    SET NOEXEC ON;
END CATCH
GO

-- -------------------------------------------------------------------------------------
-- ESTAT.nrg_ti_gasm
-- -------------------------------------------------------------------------------------
SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @MaxDeleteFraction DECIMAL(9,6) = 0.02,
        @Rows              BIGINT,
        @Ghosts            BIGINT,
        @Counted           BIGINT,
        @Deleted           BIGINT,
        @Total             BIGINT       = 0,
        @y                 INT,
        @yMax              INT,
        @Msg               NVARCHAR(2048);

BEGIN TRY
    SELECT @Rows = COUNT_BIG(*)
        FROM ESTAT.nrg_ti_gasm AS m;

    SELECT @Ghosts = COUNT_BIG(*)
        FROM ESTAT.nrg_ti_gasm AS m
        WHERE NOT EXISTS (
                SELECT 1
                    FROM Eurostat.arm.nrg_ti_gasm AS a
                    WHERE a.Freq = m.FreqCode
                      AND a.Siec = m.SiecCode
                      AND a.Partner = m.PartnerCode
                      AND a.Unit = m.UnitCode
                      AND a.Geo = m.GeoCode
                      AND a.Period = DATEFROMPARTS(m.TimeYear, m.TimeMonth, 1)
                      AND a.IsDeleted = 0
              );

    IF (CAST(@Ghosts AS DECIMAL(19,2)) > @MaxDeleteFraction * @Rows)
        BEGIN
            SET @Msg = CONCAT(N'H5 nrg_ti_gasm SKIPPED: ', @Ghosts, N' ghost row(s) of ', @Rows, N' exceed ', @MaxDeleteFraction * 100,
                              N'%. Review them (rows with no live arm key) and re-run with a larger @MaxDeleteFraction for this table.');
            RAISERROR(N'%s', 10, 1, @Msg) WITH NOWAIT;
        END
    ELSE
        BEGIN
            SELECT @y = MIN(m.TimeYear),
                   @yMax = MAX(m.TimeYear)
                FROM ESTAT.nrg_ti_gasm AS m;

            WHILE (@y <= @yMax)
                BEGIN
                    SELECT @Counted = COUNT_BIG(*)
                        FROM ESTAT.nrg_ti_gasm AS m
                        WHERE m.TimeYear = @y
                          AND NOT EXISTS (
                                SELECT 1
                                    FROM Eurostat.arm.nrg_ti_gasm AS a
                                    WHERE a.Freq = m.FreqCode
                                      AND a.Siec = m.SiecCode
                                      AND a.Partner = m.PartnerCode
                                      AND a.Unit = m.UnitCode
                                      AND a.Geo = m.GeoCode
                                      AND a.Period = DATEFROMPARTS(m.TimeYear, m.TimeMonth, 1)
                                      AND a.IsDeleted = 0
                              );

                    IF (@Counted > 0)
                        BEGIN
                            BEGIN TRANSACTION;

                            DELETE m
                                OUTPUT deleted.*, SYSUTCDATETIME(), 'Ghost'
                                    INTO ESTAT.nrg_ti_gasm_Removed
                                FROM ESTAT.nrg_ti_gasm AS m
                                WHERE m.TimeYear = @y
                                  AND NOT EXISTS (
                                        SELECT 1
                                            FROM Eurostat.arm.nrg_ti_gasm AS a
                                            WHERE a.Freq = m.FreqCode
                                              AND a.Siec = m.SiecCode
                                              AND a.Partner = m.PartnerCode
                                              AND a.Unit = m.UnitCode
                                              AND a.Geo = m.GeoCode
                                              AND a.Period = DATEFROMPARTS(m.TimeYear, m.TimeMonth, 1)
                                              AND a.IsDeleted = 0
                                      );

                            SET @Deleted = @@ROWCOUNT;

                            IF (@Deleted > @Counted * 1.1 + 100)
                                BEGIN
                                    ROLLBACK TRANSACTION;
                                    SET @Msg = CONCAT(N'H5 nrg_ti_gasm: ', @y, N' would delete ', @Deleted, N' row(s) but counted ', @Counted,
                                                      N'; arm changed during the sweep. Rolled back; re-run.');
                                    THROW 51690, @Msg, 1;
                                END

                            COMMIT TRANSACTION;

                            SET @Total += @Deleted;
                        END

                    SET @y += 1;
                END

            SET @Msg = CONCAT(N'H5 nrg_ti_gasm: ', @Total, N' ghost row(s) archived to ESTAT.nrg_ti_gasm_Removed and deleted (', @Ghosts, N' counted).');
            RAISERROR(N'%s', 0, 1, @Msg) WITH NOWAIT;
        END
END TRY
BEGIN CATCH
    IF (XACT_STATE() <> 0)
        BEGIN
            ROLLBACK TRANSACTION;
        END

    SET @Msg = CONCAT(N'H5 nrg_ti_gasm FAILED (Msg ', ERROR_NUMBER(), N'): ', ERROR_MESSAGE());

    IF (APPLOCK_MODE(N'public', N'DLP.merge_eurostat', N'Session') <> N'NoLock')
        BEGIN
            EXEC sp_releaseapplock @Resource = N'DLP.merge_eurostat', @LockOwner = 'Session';
        END

    RAISERROR(N'%s', 16, 1, @Msg);
    SET NOEXEC ON;
END CATCH
GO

-- -------------------------------------------------------------------------------------
-- ESTAT.nrg_te_gasm
-- -------------------------------------------------------------------------------------
SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @MaxDeleteFraction DECIMAL(9,6) = 0.02,
        @Rows              BIGINT,
        @Ghosts            BIGINT,
        @Counted           BIGINT,
        @Deleted           BIGINT,
        @Total             BIGINT       = 0,
        @y                 INT,
        @yMax              INT,
        @Msg               NVARCHAR(2048);

BEGIN TRY
    SELECT @Rows = COUNT_BIG(*)
        FROM ESTAT.nrg_te_gasm AS m;

    SELECT @Ghosts = COUNT_BIG(*)
        FROM ESTAT.nrg_te_gasm AS m
        WHERE NOT EXISTS (
                SELECT 1
                    FROM Eurostat.arm.nrg_te_gasm AS a
                    WHERE a.Freq = m.FreqCode
                      AND a.Siec = m.SiecCode
                      AND a.Partner = m.PartnerCode
                      AND a.Unit = m.UnitCode
                      AND a.Geo = m.GeoCode
                      AND a.Period = DATEFROMPARTS(m.TimeYear, m.TimeMonth, 1)
                      AND a.IsDeleted = 0
              );

    IF (CAST(@Ghosts AS DECIMAL(19,2)) > @MaxDeleteFraction * @Rows)
        BEGIN
            SET @Msg = CONCAT(N'H5 nrg_te_gasm SKIPPED: ', @Ghosts, N' ghost row(s) of ', @Rows, N' exceed ', @MaxDeleteFraction * 100,
                              N'%. Review them (rows with no live arm key) and re-run with a larger @MaxDeleteFraction for this table.');
            RAISERROR(N'%s', 10, 1, @Msg) WITH NOWAIT;
        END
    ELSE
        BEGIN
            SELECT @y = MIN(m.TimeYear),
                   @yMax = MAX(m.TimeYear)
                FROM ESTAT.nrg_te_gasm AS m;

            WHILE (@y <= @yMax)
                BEGIN
                    SELECT @Counted = COUNT_BIG(*)
                        FROM ESTAT.nrg_te_gasm AS m
                        WHERE m.TimeYear = @y
                          AND NOT EXISTS (
                                SELECT 1
                                    FROM Eurostat.arm.nrg_te_gasm AS a
                                    WHERE a.Freq = m.FreqCode
                                      AND a.Siec = m.SiecCode
                                      AND a.Partner = m.PartnerCode
                                      AND a.Unit = m.UnitCode
                                      AND a.Geo = m.GeoCode
                                      AND a.Period = DATEFROMPARTS(m.TimeYear, m.TimeMonth, 1)
                                      AND a.IsDeleted = 0
                              );

                    IF (@Counted > 0)
                        BEGIN
                            BEGIN TRANSACTION;

                            DELETE m
                                OUTPUT deleted.*, SYSUTCDATETIME(), 'Ghost'
                                    INTO ESTAT.nrg_te_gasm_Removed
                                FROM ESTAT.nrg_te_gasm AS m
                                WHERE m.TimeYear = @y
                                  AND NOT EXISTS (
                                        SELECT 1
                                            FROM Eurostat.arm.nrg_te_gasm AS a
                                            WHERE a.Freq = m.FreqCode
                                              AND a.Siec = m.SiecCode
                                              AND a.Partner = m.PartnerCode
                                              AND a.Unit = m.UnitCode
                                              AND a.Geo = m.GeoCode
                                              AND a.Period = DATEFROMPARTS(m.TimeYear, m.TimeMonth, 1)
                                              AND a.IsDeleted = 0
                                      );

                            SET @Deleted = @@ROWCOUNT;

                            IF (@Deleted > @Counted * 1.1 + 100)
                                BEGIN
                                    ROLLBACK TRANSACTION;
                                    SET @Msg = CONCAT(N'H5 nrg_te_gasm: ', @y, N' would delete ', @Deleted, N' row(s) but counted ', @Counted,
                                                      N'; arm changed during the sweep. Rolled back; re-run.');
                                    THROW 51690, @Msg, 1;
                                END

                            COMMIT TRANSACTION;

                            SET @Total += @Deleted;
                        END

                    SET @y += 1;
                END

            SET @Msg = CONCAT(N'H5 nrg_te_gasm: ', @Total, N' ghost row(s) archived to ESTAT.nrg_te_gasm_Removed and deleted (', @Ghosts, N' counted).');
            RAISERROR(N'%s', 0, 1, @Msg) WITH NOWAIT;
        END
END TRY
BEGIN CATCH
    IF (XACT_STATE() <> 0)
        BEGIN
            ROLLBACK TRANSACTION;
        END

    SET @Msg = CONCAT(N'H5 nrg_te_gasm FAILED (Msg ', ERROR_NUMBER(), N'): ', ERROR_MESSAGE());

    IF (APPLOCK_MODE(N'public', N'DLP.merge_eurostat', N'Session') <> N'NoLock')
        BEGIN
            EXEC sp_releaseapplock @Resource = N'DLP.merge_eurostat', @LockOwner = 'Session';
        END

    RAISERROR(N'%s', 16, 1, @Msg);
    SET NOEXEC ON;
END CATCH
GO

-- -------------------------------------------------------------------------------------
-- Release the merge applock.
-- -------------------------------------------------------------------------------------
IF (APPLOCK_MODE(N'public', N'DLP.merge_eurostat', N'Session') <> N'NoLock')
    BEGIN
        EXEC sp_releaseapplock @Resource = N'DLP.merge_eurostat', @LockOwner = 'Session';
    END
GO

SET NOEXEC OFF;
GO
