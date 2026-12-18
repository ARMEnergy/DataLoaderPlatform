USE [Mako];
GO

-- =====================================================================================
-- SoCalGas - Mako: SWITCH 1 of 2 - stop the legacy API_Loader rows 3, 6, 7
-- (design §10 step 8, first bullet; rollback §9.11)
--
-- WHERE IT RUNS    ARMH-OPSDB01 / Mako. 🔒 PROD write: owner only.
-- ORDER (§10)      Step 8, an evening after 22:40 CT (the day's final is in arm and the legacy's 22:05
--                  slot is its last vintage):
--                    1. THIS script (legacy off);
--                    2. SC-H3 2026-12-16_MakoSoCalGasArchiveAdopted.sql (archives source 1; refuses
--                       while 3/6/7 are active);
--                    3. 2026-12-18_MakoSoCalGasSwitchDlpOn.sql (step on, catch-up).
--                  Before it: the shared SH1-SH3 (sql/SoCalGas/hotfixes/2026-12-16_MakoOperationsForecast
--                  Shared1_Schema / Shared2_Backfill / Shared3_IndexesViews, quiet window 00:15-04:15 CT,
--                  unless PGE already ran them), SC-H1 2026-12-16_MakoSoCalGasLegacyPatch.sql, SC-H2
--                  sql/SoCalGas/005_MergeSoCalGasToMako.sql.
-- WHAT IT CHANGES  ONE transaction: vendor.API_Info 3, 6, 7 IsActive -> 0 (only the rows still active).
--                  Nothing else; PG&E's rows 8-11 are never touched. Prints the three rows before -> after.
-- GUARD            Refuses, changing nothing, if:
--                    * a transaction is already open in this session (the DBA's; left alone);
--                    * a row 3, 6 or 7 is missing or carries another Name (an Id re-used);
--                    * a hotfix that must precede the stop has not completed, judged by what it
--                      leaves behind:
--                        SH1-SH3  marker DLP_OF_SH3 on vendor.Operations_Forecast;
--                        SC-H1    the maintenance wrapper patched ("(SoCalGas SC-H1," in its text);
--                        SC-H2    DLP.merge_socalgas with its @CaughtUp OUTPUT parameter (a proc created
--                                 before 2026-12-18 lacks it: re-run sql/SoCalGas/005).
--                  The hotfixes are checked only when a row still has to be switched off.
-- RE-RUNNABLE      Yes. With 3, 6, 7 already inactive it changes nothing and reports them.
-- REVERT           2026-12-18_MakoSoCalGasSwitchBack.sql (disables the step first, then re-activates
--                  3, 6, 7).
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
    VALUES (3, N'SoCalGas Daily Operations'),
           (6, N'SoCalGas Daily Operations (Hourly)'),
           (7, N'SoCalGas Maintenance Impact');

-- What each earlier hotfix leaves behind. Kind: P proc exists; DF the module's text contains Detail;
-- EP extended property Detail on the object; OP the proc has OUTPUT BIT parameter Detail.
DECLARE @Need TABLE
(
    Hotfix     NVARCHAR(100) NOT NULL,
    Kind       VARCHAR(2)    NOT NULL,
    ObjectName NVARCHAR(256) NOT NULL,
    Detail     NVARCHAR(128) NULL
);

INSERT INTO @Need (Hotfix, Kind, ObjectName, Detail)
    VALUES (N'SH1-SH3 2026-12-16_MakoOperationsForecastShared1/2/3', 'EP', N'vendor.Operations_Forecast',                                         N'DLP_OF_SH3'),
           (N'SC-H1 2026-12-16_MakoSoCalGasLegacyPatch.sql',         'DF', N'vendor.usp_Operations_Forecast_Process_Raw_SoCalGas_Maintenance_Impact', N'(SoCalGas SC-H1,'),
           (N'SC-H2 sql/SoCalGas/005_MergeSoCalGasToMako.sql',       'P',  N'DLP.merge_socalgas',                                                 NULL),
           (N'SC-H2 sql/SoCalGas/005_MergeSoCalGasToMako.sql',       'OP', N'DLP.merge_socalgas',                                                 N'@CaughtUp');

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
            WHERE (n.Kind = 'P' AND OBJECT_ID(n.ObjectName, N'P') IS NULL)
               OR (n.Kind = 'DF'
                   AND NOT EXISTS (
                           SELECT 1
                               FROM sys.sql_modules AS m
                               WHERE m.object_id = OBJECT_ID(n.ObjectName)
                                 AND m.definition COLLATE DATABASE_DEFAULT LIKE N'%' + n.Detail + N'%'
                       ))
               OR (n.Kind = 'EP'
                   AND NOT EXISTS (
                           SELECT 1
                               FROM sys.extended_properties AS ep
                               WHERE ep.class = 1
                                 AND ep.major_id = OBJECT_ID(n.ObjectName)
                                 AND ep.minor_id = 0
                                 AND ep.name COLLATE DATABASE_DEFAULT = n.Detail
                       ))
               OR (n.Kind = 'OP'
                   AND NOT EXISTS (
                           SELECT 1
                               FROM sys.parameters AS p
                               WHERE p.object_id = OBJECT_ID(n.ObjectName, N'P')
                                 AND p.name COLLATE DATABASE_DEFAULT = n.Detail
                                 AND p.is_output = 1
                                 AND TYPE_NAME(p.user_type_id) = N'bit'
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

        RAISERROR(N'SoCalGas SwitchLegacyOff refused, nothing changed:%s', 16, 1, @Problems);
    END
ELSE IF (@ToChange = 0)
    BEGIN
        PRINT N'SoCalGas SwitchLegacyOff: vendor.API_Info 3, 6, 7 are already inactive; nothing to change.';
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

            PRINT CONCAT(N'SoCalGas SwitchLegacyOff: ', @Changed, N' legacy row(s) switched off. Next: SC-H3 2026-12-16_MakoSoCalGasArchiveAdopted.sql, then 2026-12-18_MakoSoCalGasSwitchDlpOn.sql.');
        END TRY
        BEGIN CATCH
            -- Only this script's own transaction can be open here: it refused to start inside one.
            IF (XACT_STATE() <> 0)
                BEGIN
                    ROLLBACK TRANSACTION;
                END

            SET @Refused = 1;
            SET @Msg = CONCAT(N'SoCalGas SwitchLegacyOff FAILED (', ERROR_NUMBER(), N'): ', ERROR_MESSAGE(), N' Rolled back; nothing changed.');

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

PRINT CONCAT(N'SoCalGas SwitchLegacyOff - before -> after:', NCHAR(10), @Report);

IF (@Refused = 1)
    BEGIN
        SET NOEXEC ON;
    END
GO

SET NOEXEC OFF;
GO
