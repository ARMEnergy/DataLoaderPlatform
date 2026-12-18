USE [Mako];
GO

-- =====================================================================================
-- Gaslytics - Mako: SWITCH 1 of 2 - stop the legacy API_Loader rows 63, 64, 65
-- (design §9 step 8.1; rollback §8.7)
--
-- WHERE IT RUNS    ARMH-OPSDB01 / Mako. 🔒 PROD write: owner only.
-- ORDER (§9)       Step 8, an evening after the 20:31 CT E-cycle posting:
--                    8.1 THIS script (legacy off; from here on V2 stops changing);
--                    8.2 H2a 2026-12-16_MakoGaslyticsPipelineFlowsBuild.sql (its V2 part, and its V1
--                        part if step 6 did not run it);
--                    8.3 H2b 2026-12-16_MakoGaslyticsPipelineFlowsSwap.sql;
--                    8.4 H3 sql/Gaslytics/005_MergeGaslyticsToMako.sql;
--                    8.5 H4b 2026-12-16_MakoGaslyticsViewsPipelineFlows.sql;
--                    8.6 2026-12-18_MakoGaslyticsSwitchDlpOn.sql (step on, overnight catch-up);
--                    8.7 H5 2026-12-16_MakoGaslyticsGhostSweep.sql.
--                  Before it (step 6): H1 2026-12-16_MakoGaslyticsSmallTables.sql (between two legacy
--                  ticks), then H4a 2026-12-16_MakoGaslyticsViewsSmall.sql. H2a, H2b, H3 and H4b run
--                  AFTER this script, so they are not checked here.
-- WHAT IT CHANGES  ONE transaction: vendor.API_Info 63, 64, 65 IsActive -> 0 (only the rows still
--                  active). Nothing else. Prints the three rows before -> after.
-- GUARD            Refuses, changing nothing, if:
--                    * a transaction is already open in this session (the DBA's; left alone);
--                    * a row 63, 64 or 65 is missing or carries another Name (an Id re-used);
--                    * H1 or H4a has not completed, judged by what it leaves behind:
--                        H1   IX_Gaslytics_14_Day_Ahead_dlp_last_update and
--                             IX_Gaslytics_Market_Balances_dlp_last_update (created after the re-key),
--                             vendor.Gaslytics_14_Day_Ahead.ReportDate, and both legacy procs patched
--                             ("(Gaslytics H1," in their text);
--                        H4a  vendor.v_Gaslytics_14_Day_Ahead and vendor.v_Gaslytics_Market_Balances
--                             carry "(Gaslytics H4a)".
--                  The hotfixes are checked only when a row still has to be switched off.
-- RE-RUNNABLE      Yes. With 63-65 already inactive it changes nothing and reports them.
-- REVERT           2026-12-18_MakoGaslyticsSwitchBack.sql (disables the step first, then re-activates
--                  63-65). Before H2b it simply restarts the legacy on the old V1/V2.
-- =====================================================================================

SET IMPLICIT_TRANSACTIONS OFF;
SET NOCOUNT ON;
SET XACT_ABORT ON;
GO

DECLARE @Problems NVARCHAR(4000) = N'',
        @Bad      NVARCHAR(MAX),
        @ToChange INT            = 0,
        @Changed  INT,
        @Refused  BIT            = 0,
        @Report   NVARCHAR(MAX),
        @Msg      NVARCHAR(2048);

-- The legacy rows (verified 2026-12-18: all IsActive = 1).
DECLARE @Rows TABLE
(
    Id        INT           NOT NULL PRIMARY KEY,
    Name      NVARCHAR(200) NOT NULL,
    WasActive BIT           NULL,
    NowActive BIT           NULL
);

INSERT INTO @Rows (Id, Name)
    VALUES (63, N'Gaslytics 14-day Ahead'),
           (64, N'Gaslytics Market Balances'),
           (65, N'Gaslytics Pipeline Flows');

-- What each earlier hotfix leaves behind. Kind: C column Detail exists; IX index Detail on the table;
-- DF the module's text contains Detail.
DECLARE @Need TABLE
(
    Hotfix     NVARCHAR(100) NOT NULL,
    Kind       VARCHAR(2)    NOT NULL,
    ObjectName NVARCHAR(256) NOT NULL,
    Detail     NVARCHAR(128) NULL
);

INSERT INTO @Need (Hotfix, Kind, ObjectName, Detail)
    VALUES (N'H1 2026-12-16_MakoGaslyticsSmallTables.sql', 'IX', N'vendor.Gaslytics_14_Day_Ahead',                       N'IX_Gaslytics_14_Day_Ahead_dlp_last_update'),
           (N'H1 2026-12-16_MakoGaslyticsSmallTables.sql', 'IX', N'vendor.Gaslytics_Market_Balances',                    N'IX_Gaslytics_Market_Balances_dlp_last_update'),
           (N'H1 2026-12-16_MakoGaslyticsSmallTables.sql', 'C',  N'vendor.Gaslytics_14_Day_Ahead',                       N'ReportDate'),
           (N'H1 2026-12-16_MakoGaslyticsSmallTables.sql', 'DF', N'staging.usp_API_Gaslytics_14_Day_Ahead_Process',      N'(Gaslytics H1,'),
           (N'H1 2026-12-16_MakoGaslyticsSmallTables.sql', 'DF', N'staging.usp_API_Gaslytics_Market_Balances_Process',   N'(Gaslytics H1,'),
           (N'H4a 2026-12-16_MakoGaslyticsViewsSmall.sql', 'DF', N'vendor.v_Gaslytics_14_Day_Ahead',                     N'(Gaslytics H4a)'),
           (N'H4a 2026-12-16_MakoGaslyticsViewsSmall.sql', 'DF', N'vendor.v_Gaslytics_Market_Balances',                  N'(Gaslytics H4a)');

-- -------------------------------------------------------------------------------------
-- Guards (read-only).
-- -------------------------------------------------------------------------------------
-- A transaction already open in this session is the DBA's (this script opens its own only after
-- every guard passed). It would swallow the COMMIT below, so refuse and leave it alone.
IF (@@TRANCOUNT > 0)
    BEGIN
        SET @Problems += CONCAT(N' A transaction is already open in this session (@@TRANCOUNT ', @@TRANCOUNT,
                                N'); commit or roll it back yourself, then re-run.');
    END

UPDATE r
    SET r.WasActive = a.IsActive
    FROM @Rows AS r
        JOIN vendor.API_Info AS a
            ON a.Id = r.Id;

SELECT @Bad = STRING_AGG(CAST(CONCAT(r.Id, N' (expected ''', r.Name, N''', found ',
                                     ISNULL(N'''' + CONVERT(NVARCHAR(200), a.Name) + N'''', N'no row'), N')') AS NVARCHAR(MAX)), N'; ')
    FROM @Rows AS r
        LEFT JOIN vendor.API_Info AS a
            ON a.Id = r.Id
    WHERE a.Id IS NULL
       OR ISNULL(CONVERT(NVARCHAR(200), a.Name), N'') COLLATE DATABASE_DEFAULT <> r.Name;

IF (@Bad IS NOT NULL)
    BEGIN
        SET @Problems += CONCAT(N' vendor.API_Info row missing or renamed (an Id re-used?): ', LEFT(@Bad, 1500), N'.');
    END

SELECT @ToChange = COUNT(*)
    FROM @Rows AS r
    WHERE r.WasActive = 1;

-- The hotfixes matter only when something is still to be switched off.
IF (@ToChange > 0)
    BEGIN
        SET @Bad = NULL;

        SELECT @Bad = STRING_AGG(CAST(CONCAT(n.Hotfix, N': ', n.ObjectName, ISNULL(N' ' + n.Detail, N'')) AS NVARCHAR(MAX)), N'; ')
            FROM @Need AS n
            WHERE (n.Kind = 'C' AND COL_LENGTH(n.ObjectName, n.Detail) IS NULL)
               OR (n.Kind = 'IX'
                   AND NOT EXISTS (
                           SELECT 1
                               FROM sys.indexes AS i
                               WHERE i.object_id = OBJECT_ID(n.ObjectName, N'U')
                                 AND i.name COLLATE DATABASE_DEFAULT = n.Detail
                       ))
               OR (n.Kind = 'DF'
                   AND NOT EXISTS (
                           SELECT 1
                               FROM sys.sql_modules AS m
                               WHERE m.object_id = OBJECT_ID(n.ObjectName)
                                 AND m.definition COLLATE DATABASE_DEFAULT LIKE N'%' + n.Detail + N'%'
                       ));

        IF (@Bad IS NOT NULL)
            BEGIN
                SET @Problems += CONCAT(N' Not completed yet (run the named hotfix first): ', LEFT(@Bad, 2500), N'.');
            END
    END

-- -------------------------------------------------------------------------------------
-- The switch: ONE transaction, only when every guard passed.
-- -------------------------------------------------------------------------------------
IF (@Problems <> N'')
    BEGIN
        SET @Refused = 1;

        RAISERROR(N'Gaslytics SwitchLegacyOff refused, nothing changed:%s', 16, 1, @Problems);
    END
ELSE IF (@ToChange = 0)
    BEGIN
        PRINT N'Gaslytics SwitchLegacyOff: vendor.API_Info 63, 64, 65 are already inactive; nothing to change.';
    END
ELSE
    BEGIN
        BEGIN TRY
            BEGIN TRANSACTION;

            UPDATE a
                SET a.IsActive = 0
                FROM vendor.API_Info AS a
                    JOIN @Rows AS r
                        ON  r.Id = a.Id
                        AND r.Name = CONVERT(NVARCHAR(200), a.Name) COLLATE DATABASE_DEFAULT
                WHERE a.IsActive = 1;

            SET @Changed = @@ROWCOUNT;

            IF (@Changed <> @ToChange)
                BEGIN
                    SET @Msg = CONCAT(N'switched off ', @Changed, N' row(s) where ', @ToChange, N' were expected; rolling back.');
                    THROW 51790, @Msg, 1;
                END

            COMMIT TRANSACTION;

            PRINT CONCAT(N'Gaslytics SwitchLegacyOff: ', @Changed, N' legacy row(s) switched off; V2 stops changing. Next (§9 step 8.2-8.6): H2a (V2 part), H2b, H3 (sql/Gaslytics/005), H4b, then 2026-12-18_MakoGaslyticsSwitchDlpOn.sql.');
        END TRY
        BEGIN CATCH
            -- Only this script's own transaction can be open here: it refused to start inside one.
            IF (XACT_STATE() <> 0)
                BEGIN
                    ROLLBACK TRANSACTION;
                END

            SET @Refused = 1;
            SET @Msg = CONCAT(N'Gaslytics SwitchLegacyOff FAILED (', ERROR_NUMBER(), N'): ', ERROR_MESSAGE(), N' Rolled back; nothing changed.');

            RAISERROR(N'%s', 16, 1, @Msg);
        END CATCH
    END

-- -------------------------------------------------------------------------------------
-- Report: before -> after.
-- -------------------------------------------------------------------------------------
UPDATE r
    SET r.NowActive = a.IsActive
    FROM @Rows AS r
        JOIN vendor.API_Info AS a
            ON a.Id = r.Id;

SELECT @Report = STRING_AGG(CAST(CONCAT(N'  vendor.API_Info ', r.Id, N'  ', r.Name, N'  IsActive ',
                                        ISNULL(CONVERT(NVARCHAR(1), r.WasActive), N'-'), N' -> ', ISNULL(CONVERT(NVARCHAR(1), r.NowActive), N'-'),
                                        CASE WHEN ISNULL(r.WasActive, 0) <> ISNULL(r.NowActive, 0) THEN N'   (changed)' ELSE N'' END) AS NVARCHAR(MAX)), NCHAR(10))
                    WITHIN GROUP (ORDER BY r.Id)
    FROM @Rows AS r;

PRINT CONCAT(N'Gaslytics SwitchLegacyOff - before -> after:', NCHAR(10), @Report);

IF (@Refused = 1)
    BEGIN
        SET NOEXEC ON;
    END
GO

SET NOEXEC OFF;
GO
