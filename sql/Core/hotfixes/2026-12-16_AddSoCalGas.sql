USE [DataLoaderPlatform];
GO

-- =============================================================================
-- 2026-12-16_AddSoCalGas.sql
-- Registers the new SoCalGas loader (design docs/design/SoCalGas.md §9.7, §9.10 "Core", §10, §11):
--   * core.LoaderInfo          'SoCalGas'
--   * core.LoaderSchedule      ScheduleSourceId 2 (dispatcher), TaskName NULL - there is no
--                              \DLP\SoCalGas task to hand over from
--   * core.LoaderScheduleCron  '7,22,37,52 6-23 * * *'  (US Central wall clock, every 15 minutes
--                              06:07-23:52, 72 runs a day, SC3: intra-day versions of the Daily
--                              Operations page exist only while they are current (S2); :22/:37
--                              straddle the ~20:15-20:22 PT final and :52 confirms it; the 06:07
--                              start falls after the daily 11:00-11:04:30 UTC host stall)
--   * core.AdditionalProcesses ProcessText 'Mako.DLP.merge_socalgas' (the BARE proc name, as the
--                              existing rows hold it - not 'EXEC ...'), ProcessOrder 1, Enabled = 0
--
-- ⚠ The merge step is registered DISABLED. It is enabled only at the switch (§10 step 8), after
--   SH1-SH3, SC-H1 and SC-H2 exist in Mako, API_Info 3/6/7 are inactive, SC-H3 has archived source 1
--   and the manual catch-up printed "caught up"; enabling it earlier makes every run fail the step
--   (the proc does not exist yet) and raises ADDPROC_FAILED. Re-running this script NEVER changes
--   Enabled on an existing row, so it cannot undo the switch.
--
-- WHERE IT RUNS  ARMH-OPSDB01 / DataLoaderPlatform. 🔒 PROD write: owner only.
-- ORDER (§10)    Step 4, in this order:
--                  1. sql/SoCalGas 001 -> 002 -> 003 -> 004 deployed (step 2);
--                  2. config committed and pushed: Loaders:SoCalGas, Platform:Watchdog:Loaders:
--                     SoCalGas { MaxGapHours: 8 }, RunDeadlineMinutes:SoCalGas 30, and SoCalGas in
--                     Platform:EnabledLoaders (only after 1);
--                  3. scripts\Release.ps1 - the release carrying that config goes live BEFORE this
--                     script runs;
--                  4. scripts\Generate-Launchers.ps1 (SoCalGas.cmd);
--                  5. THIS script. It registers the schedule DISABLED, so nothing starts yet.
--                     No core.Param row: the site is public (§10 step 3);
--                  6. ENABLE (below). The dispatcher starts the loader at the next :07/:22/:37/:52
--                     slot after it commits.
-- IDEMPOTENT     Inserts only what is missing. Refuses (changes nothing) if SoCalGas already has a
--                cron line this script does not know, or another post-run step at ProcessOrder 1,
--                or the merge proc at another ProcessOrder.
-- ENABLE         The schedule is registered DISABLED, so registering before the release cannot
--                make the dispatcher fail on a missing launcher every slot (that happened to
--                Gaslytics on 2026-12-16). After the release and Generate-Launchers (SoCalGas.cmd
--                exists), start it with:
--                  UPDATE core.LoaderSchedule SET IsEnabled = 1
--                      WHERE LoaderId = (SELECT Id FROM core.LoaderInfo WHERE Name = 'SoCalGas');
-- REVERT         Stop scheduling:   UPDATE core.LoaderSchedule SET IsEnabled = 0
--                                   WHERE LoaderId = (SELECT Id FROM core.LoaderInfo WHERE Name = 'SoCalGas');
--                Disable the merge: UPDATE core.AdditionalProcesses SET Enabled = 0
--                                   WHERE ProcessText = N'Mako.DLP.merge_socalgas';
--                (rows are kept for history; core.LoaderRun/LoadLog reference the loader by name)
-- =============================================================================

SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @Cron TABLE (CronExpression VARCHAR(100) NOT NULL PRIMARY KEY);

INSERT INTO @Cron (CronExpression)
    VALUES ('7,22,37,52 6-23 * * *');

DECLARE @Steps TABLE (ProcessText NVARCHAR(500) NOT NULL PRIMARY KEY, ProcessOrder INT NOT NULL UNIQUE);

INSERT INTO @Steps (ProcessText, ProcessOrder)
    VALUES (N'Mako.DLP.merge_socalgas', 1);

DECLARE @LoaderId INT;

BEGIN TRANSACTION;

IF (NOT EXISTS (
        SELECT 1
            FROM core.LoaderInfo
            WHERE Name = 'SoCalGas'
    ))
    BEGIN
        INSERT INTO core.LoaderInfo (Name, Description)
            VALUES ('SoCalGas', 'SoCalGas Envoy (public): Daily Operations page versions (15-minute poll) and the Maintenance Impact ledger with per-event detail. Replaces API_Loader ids 3/6/7; feeds Mako sources 1, 4, 5 via DLP.merge_socalgas.');
    END

SELECT @LoaderId = Id
    FROM core.LoaderInfo
    WHERE Name = 'SoCalGas';

IF (EXISTS (
        SELECT 1
            FROM core.LoaderScheduleCron AS c
            WHERE c.LoaderId = @LoaderId
              AND c.CronExpression NOT IN (
                    SELECT CronExpression
                        FROM @Cron
                  )
    ))
    BEGIN
        THROW 51120, N'2026-12-16_AddSoCalGas: SoCalGas has a cron line this script does not expect. Nothing changed.', 1;
    END

IF (EXISTS (
        SELECT 1
            FROM core.AdditionalProcesses AS ap
                LEFT JOIN @Steps AS s
                    ON s.ProcessText = ap.ProcessText
            WHERE ap.LoaderId = @LoaderId
              AND (   (ap.ProcessOrder = 1 AND s.ProcessText IS NULL)
                   OR (s.ProcessText IS NOT NULL AND ap.ProcessOrder <> s.ProcessOrder))
    ))
    BEGIN
        THROW 51121, N'2026-12-16_AddSoCalGas: SoCalGas already has a different post-run step at ProcessOrder 1, or Mako.DLP.merge_socalgas at another order. Nothing changed.', 1;
    END

IF (NOT EXISTS (
        SELECT 1
            FROM core.LoaderSchedule
            WHERE LoaderId = @LoaderId
    ))
    BEGIN
        -- Registered DISABLED (IsEnabled defaults to 1). Enabling is a separate cutover step,
        -- run only once the release with SoCalGas.cmd exists (see ENABLE in the header).
        INSERT INTO core.LoaderSchedule (LoaderId, ScheduleSourceId, TaskName, IsEnabled)
            VALUES (@LoaderId, 2, NULL, 0);
    END

INSERT INTO core.LoaderScheduleCron (LoaderId, CronExpression)
    SELECT @LoaderId, n.CronExpression
        FROM @Cron AS n
        WHERE NOT EXISTS (
                SELECT 1
                    FROM core.LoaderScheduleCron AS x
                    WHERE x.LoaderId = @LoaderId
                      AND x.CronExpression = n.CronExpression
              );

-- Missing steps only, always DISABLED; an existing row's Enabled is never touched.
INSERT INTO core.AdditionalProcesses (LoaderId, ProcessText, ProcessOrder, Enabled)
    SELECT @LoaderId, s.ProcessText, s.ProcessOrder, 0
        FROM @Steps AS s
        WHERE NOT EXISTS (
                SELECT 1
                    FROM core.AdditionalProcesses AS ap
                    WHERE ap.LoaderId = @LoaderId
                      AND ap.ProcessText = s.ProcessText
              );

COMMIT TRANSACTION;

SELECT li.Name, s.ScheduleSourceId, s.TaskName, s.IsEnabled, c.CronExpression
    FROM core.LoaderInfo AS li
        JOIN core.LoaderSchedule AS s
            ON s.LoaderId = li.Id
        LEFT JOIN core.LoaderScheduleCron AS c
            ON c.LoaderId = li.Id
    WHERE li.Name = 'SoCalGas'
    ORDER BY c.CronExpression;

SELECT ap.Id, ap.ProcessText, ap.ProcessOrder, ap.Enabled
    FROM core.AdditionalProcesses AS ap
        JOIN core.LoaderInfo AS li
            ON li.Id = ap.LoaderId
    WHERE li.Name = 'SoCalGas'
    ORDER BY ap.ProcessOrder;
GO
