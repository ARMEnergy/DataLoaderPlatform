USE [DataLoaderPlatform];
GO

-- =============================================================================
-- 2026-12-16_AddPGE.sql
-- Registers the new PGE loader (design docs/design/PGE.md §9.3, §9.6 "Core", §10, §11):
--   * core.LoaderInfo          'PGE'
--   * core.LoaderSchedule      ScheduleSourceId 2 (dispatcher), TaskName NULL - there is no
--                              \DLP\PGE task to hand over from
--   * core.LoaderScheduleCron  '12,27,42,57 0-1,7-23 * * *'  (US Central wall clock, every 15
--                              minutes 07:12-23:57 plus the late window 00:12-01:57 = 22:12-23:57 PT,
--                              76 runs a day; PG9 as extended by PG11 - PENDING owner confirmation,
--                              proposed default implemented: the late window catches the announced
--                              11:00 PM PT plan for its own issue day, which cannot be re-read later.
--                              :12/:27/:42/:57 avoid :00, the busy :05 and SoCalGas's :07/:22/:37/:52.
--                              Without PG11 the line is '12,27,42,57 7-23 * * *')
--   * core.AdditionalProcesses ProcessText 'Mako.DLP.merge_pge' (the BARE proc name, as the
--                              existing rows hold it - not 'EXEC ...'), ProcessOrder 1, Enabled = 0
--
-- ⚠ The merge step is registered DISABLED. It is enabled only at the switch (§10 step 8), after
--   SH1-SH3, PG-H1 and PG-H2 exist in Mako, API_Info 8-11 are inactive, PG-H3 has archived sources
--   7 and 9 and the manual catch-up printed "caught up"; enabling it earlier makes every run fail
--   the step (the proc does not exist yet) and raises ADDPROC_FAILED. Re-running this script NEVER
--   changes Enabled on an existing row, so it cannot undo the switch.
--
-- WHERE IT RUNS  ARMH-OPSDB01 / DataLoaderPlatform. 🔒 PROD write: owner only.
-- ORDER (§10)    Step 4, in this order:
--                  1. sql/PGE 001 -> 002 -> 003 -> 004 deployed (step 2);
--                  2. config committed and pushed: Loaders:PGE, Platform:Watchdog:Loaders:PGE
--                     { MaxGapHours: 7 }, RunDeadlineMinutes:PGE 30, and PGE in
--                     Platform:EnabledLoaders (only after 1);
--                  3. scripts\Release.ps1 - the release carrying that config goes live BEFORE this
--                     script runs;
--                  4. scripts\Generate-Launchers.ps1 (PGE.cmd);
--                  5. THIS script. It registers the schedule DISABLED, so nothing starts yet.
--                     No core.Param row: the archive is public (§10 step 3);
--                  6. ENABLE (below). The dispatcher starts the loader at the next :12/:27/:42/:57
--                     slot after it commits.
-- IDEMPOTENT     Inserts only what is missing. Refuses (changes nothing) if PGE already has a cron
--                line this script does not know, or another post-run step at ProcessOrder 1, or
--                the merge proc at another ProcessOrder. (If the owner rejects PG11, delete the
--                cron row and re-run with the PG9 line instead.)
-- ENABLE         The schedule is registered DISABLED, so registering before the release cannot
--                make the dispatcher fail on a missing launcher every slot (that happened to
--                Gaslytics on 2026-12-16). After the release and Generate-Launchers (PGE.cmd
--                exists), start it with:
--                  UPDATE core.LoaderSchedule SET IsEnabled = 1
--                      WHERE LoaderId = (SELECT Id FROM core.LoaderInfo WHERE Name = 'PGE');
-- REVERT         Stop scheduling:   UPDATE core.LoaderSchedule SET IsEnabled = 0
--                                   WHERE LoaderId = (SELECT Id FROM core.LoaderInfo WHERE Name = 'PGE');
--                Disable the merge: UPDATE core.AdditionalProcesses SET Enabled = 0
--                                   WHERE ProcessText = N'Mako.DLP.merge_pge';
--                (rows are kept for history; core.LoaderRun/LoadLog reference the loader by name)
-- =============================================================================

SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @Cron TABLE (CronExpression VARCHAR(100) NOT NULL PRIMARY KEY);

INSERT INTO @Cron (CronExpression)
    VALUES ('12,27,42,57 0-1,7-23 * * *');

DECLARE @Steps TABLE (ProcessText NVARCHAR(500) NOT NULL PRIMARY KEY, ProcessOrder INT NOT NULL UNIQUE);

INSERT INTO @Steps (ProcessText, ProcessOrder)
    VALUES (N'Mako.DLP.merge_pge', 1);

DECLARE @LoaderId INT;

BEGIN TRANSACTION;

IF (NOT EXISTS (
        SELECT 1
            FROM core.LoaderInfo
            WHERE Name = 'PGE'
    ))
    BEGIN
        INSERT INTO core.LoaderInfo (Name, Description)
            VALUES ('PGE', 'PG&E Gas Transmission Pipe Ranger archives (public): storage activity and supply & demand, actuals from 2015 and live forecast versions. Replaces API_Loader ids 8-11; feeds Mako sources 6-9 via DLP.merge_pge.');
    END

SELECT @LoaderId = Id
    FROM core.LoaderInfo
    WHERE Name = 'PGE';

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
        THROW 51120, N'2026-12-16_AddPGE: PGE has a cron line this script does not expect. Nothing changed.', 1;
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
        THROW 51121, N'2026-12-16_AddPGE: PGE already has a different post-run step at ProcessOrder 1, or Mako.DLP.merge_pge at another order. Nothing changed.', 1;
    END

IF (NOT EXISTS (
        SELECT 1
            FROM core.LoaderSchedule
            WHERE LoaderId = @LoaderId
    ))
    BEGIN
        -- Registered DISABLED (IsEnabled defaults to 1). Enabling is a separate cutover step,
        -- run only once the release with PGE.cmd exists (see ENABLE in the header).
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
    WHERE li.Name = 'PGE'
    ORDER BY c.CronExpression;

SELECT ap.Id, ap.ProcessText, ap.ProcessOrder, ap.Enabled
    FROM core.AdditionalProcesses AS ap
        JOIN core.LoaderInfo AS li
            ON li.Id = ap.LoaderId
    WHERE li.Name = 'PGE'
    ORDER BY ap.ProcessOrder;
GO
