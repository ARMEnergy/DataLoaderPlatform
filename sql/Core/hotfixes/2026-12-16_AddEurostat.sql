USE [DataLoaderPlatform];
GO

-- =============================================================================
-- 2026-12-16_AddEurostat.sql
-- Registers the new Eurostat loader (design docs/design/Eurostat.md §9.5 "Core", §10, §11):
--   * core.LoaderInfo          'Eurostat'
--   * core.LoaderSchedule      ScheduleSourceId 2 (dispatcher), TaskName NULL - there is no
--                              \DLP\Eurostat task to hand over from
--   * core.LoaderScheduleCron  '20 4-6,16-18 * * *'  (E10; US Central wall clock: 04:20,
--                              05:20, 06:20, 16:20, 17:20, 18:20 - 20 minutes after the
--                              11:00 / 23:00 Luxembourg releases, the same releases in the
--                              DST-mismatch weeks, and one retry each)
--   * core.AdditionalProcesses ProcessText 'Mako.DLP.merge_eurostat' (the BARE proc name, as
--                              the existing rows hold it - not 'EXEC ...'), ProcessOrder 1,
--                              Enabled = 0
--
-- ⚠ The merge step is registered DISABLED. It is enabled only at the switch (§10 step 8),
--   after H1, H2, H3 and H4 exist in Mako and the catch-up has printed "caught up"; enabling
--   it earlier makes every run fail the step (the proc does not exist yet) and raises
--   ADDPROC_FAILED. Re-running this script NEVER changes Enabled on an existing row, so it
--   cannot undo the switch.
--
-- WHERE IT RUNS  ARMH-OPSDB01 / DataLoaderPlatform. 🔒 PROD write: owner only.
-- ORDER (§10)    Step 4, in this order:
--                  1. sql/Eurostat 001 -> 002 -> 003 -> 004 deployed (step 2);
--                  2. config committed and pushed: Loaders:Eurostat, Platform:Watchdog:
--                     Loaders:Eurostat { MaxGapHours: 13 }, RunDeadlineMinutes:Eurostat 120,
--                     and Eurostat in Platform:EnabledLoaders (only after 1);
--                  3. scripts\Release.ps1 - the release carrying that config goes live
--                     BEFORE this script runs;
--                  4. scripts\Generate-Launchers.ps1 (Eurostat.cmd);
--                  5. THIS script. It registers the schedule DISABLED, so nothing starts yet.
--                     No core.Param row: the API is public (§10 step 3);
--                  6. ENABLE (below). The dispatcher starts the loader at the next :20 slot
--                     after it commits.
-- IDEMPOTENT     Inserts only what is missing. Refuses (changes nothing) if Eurostat already
--                has a cron line this script does not know, or another post-run step at
--                ProcessOrder 1.
-- ENABLE         The schedule is registered DISABLED, so registering before the release
--                cannot make the dispatcher fail on a missing launcher every slot (that
--                happened to Gaslytics on 2026-12-16). After the release and
--                Generate-Launchers (Eurostat.cmd exists), start it with:
--                  UPDATE core.LoaderSchedule SET IsEnabled = 1
--                      WHERE LoaderId = (SELECT Id FROM core.LoaderInfo WHERE Name = 'Eurostat');
-- REVERT         Stop scheduling:   UPDATE core.LoaderSchedule SET IsEnabled = 0
--                                   WHERE LoaderId = (SELECT Id FROM core.LoaderInfo WHERE Name = 'Eurostat');
--                Disable the merge: UPDATE core.AdditionalProcesses SET Enabled = 0
--                                   WHERE ProcessText = N'Mako.DLP.merge_eurostat';
--                (rows are kept for history; core.LoaderRun/LoadLog reference the loader by name)
-- =============================================================================

SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @Cron TABLE (CronExpression VARCHAR(100) NOT NULL PRIMARY KEY);

INSERT INTO @Cron (CronExpression)
    VALUES ('20 4-6,16-18 * * *');

DECLARE @ProcessText NVARCHAR(500) = N'Mako.DLP.merge_eurostat',
        @LoaderId    INT;

BEGIN TRANSACTION;

IF (NOT EXISTS (
        SELECT 1
            FROM core.LoaderInfo
            WHERE Name = 'Eurostat'
    ))
    BEGIN
        INSERT INTO core.LoaderInfo (Name, Description)
            VALUES ('Eurostat', 'Eurostat dissemination API (JSON-stat): nrg_cb_gasm, nrg_ti_gasm, nrg_te_gasm, nrg_cb_pem, nrg_chdd_m. Replaces API_Loader ids 37-41; feeds Mako ESTAT via DLP.merge_eurostat.');
    END

SELECT @LoaderId = Id
    FROM core.LoaderInfo
    WHERE Name = 'Eurostat';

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
        THROW 51118, N'2026-12-16_AddEurostat: Eurostat has a cron line this script does not expect. Nothing changed.', 1;
    END

IF (EXISTS (
        SELECT 1
            FROM core.AdditionalProcesses AS ap
            WHERE ap.LoaderId = @LoaderId
              AND ap.ProcessOrder = 1
              AND ap.ProcessText <> @ProcessText
    ))
    BEGIN
        THROW 51119, N'2026-12-16_AddEurostat: Eurostat already has a different post-run step at ProcessOrder 1. Nothing changed.', 1;
    END

IF (NOT EXISTS (
        SELECT 1
            FROM core.LoaderSchedule
            WHERE LoaderId = @LoaderId
    ))
    BEGIN
        -- Registered DISABLED (IsEnabled defaults to 1). Enabling is a separate cutover step,
        -- run only once the release with Eurostat.cmd exists (see ENABLE in the header).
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

IF (NOT EXISTS (
        SELECT 1
            FROM core.AdditionalProcesses AS ap
            WHERE ap.LoaderId = @LoaderId
              AND ap.ProcessText = @ProcessText
    ))
    BEGIN
        INSERT INTO core.AdditionalProcesses (LoaderId, ProcessText, ProcessOrder, Enabled)
            VALUES (@LoaderId, @ProcessText, 1, 0);
    END

COMMIT TRANSACTION;

SELECT li.Name, s.ScheduleSourceId, s.TaskName, s.IsEnabled, c.CronExpression
    FROM core.LoaderInfo AS li
        JOIN core.LoaderSchedule AS s
            ON s.LoaderId = li.Id
        LEFT JOIN core.LoaderScheduleCron AS c
            ON c.LoaderId = li.Id
    WHERE li.Name = 'Eurostat'
    ORDER BY c.CronExpression;

SELECT ap.Id, ap.ProcessText, ap.ProcessOrder, ap.Enabled
    FROM core.AdditionalProcesses AS ap
        JOIN core.LoaderInfo AS li
            ON li.Id = ap.LoaderId
    WHERE li.Name = 'Eurostat'
    ORDER BY ap.ProcessOrder;
GO
