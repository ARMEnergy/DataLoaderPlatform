USE [Mako];
GO

-- =====================================================================================
-- TCEnergy - Mako: SWITCH 1 of 2 - stop the legacy API_Loader rows 16, 24, 25 (and 23 if gate G-T1
-- passed) (design §10 step 8, first bullet; TC12; rollback §9.8)
--
-- WHERE IT RUNS    ARMH-OPSDB01 / Mako. 🔒 PROD write: owner only.
-- ORDER (§10)      Step 8, a weekday after 11:30 Central (after the GDSR final):
--                    1. THIS script (legacy off);
--                    2. 2026-12-18_MakoTcEnergySwitchDlpOn.sql with the SAME @IncludeGpMmcf.
--                  Before it, all 13:00-16:00 Central (§9.7): H1 2026-12-16_MakoTcEnergyGasDaySummary.sql,
--                  H2 2026-12-16_MakoTcEnergyNgtlE6M3.sql, H3 2026-12-16_MakoTcEnergyNgtlOutages.sql,
--                  H4 2026-12-16_MakoTcEnergyNgtlGpMmcf.sql, H5 sql/TCEnergy/005_MergeTCEnergyToMako.sql,
--                  H6 sql/TCEnergy/006_MergeTCEnergyGpMmcfToMako.sql, H7 2026-12-16_MakoTcEnergyViews.sql,
--                  H7b 2026-12-16_MakoTcEnergySignViews.sql.
-- ⚠ @IncludeGpMmcf  (first batch) 0 = rows 16, 24, 25 only: #23 stays on the legacy. Set it to 1 ONLY
--                  if gate G-T1 passed (§10 step 5) - then row 23 switches too. If G-T1 passes later,
--                  re-run this script (and then SwitchDlpOn) with 1: the other rows are already off.
-- WHAT IT CHANGES  ONE transaction: vendor.API_Info 16, 24, 25 (+ 23) IsActive -> 0, only the rows still
--                  active. Nothing else. Prints the four rows before -> after (23 always shown).
-- GUARD            Refuses, changing nothing, if:
--                    * a transaction is already open in this session (the DBA's; left alone);
--                    * a row 16, 23, 24 or 25 is missing or carries another Name (an Id re-used);
--                    * a hotfix that must precede the stop has not completed, judged by what it
--                      leaves behind:
--                        H1  UX_TC_Energy_Gas_Day_Summary_NaturalKey, vendor.TC_Energy_Gas_Day_Summary_Removed,
--                            the legacy proc patched ("(TCEnergy H1," in its text);
--                        H2  canada.TC_Energy_NGTL_E6M3.PublishedAt, the legacy proc patched ("(TCEnergy H2,");
--                        H3  extended property DLP_L25_1_Corrected, the legacy proc patched ("(TCEnergy H3,");
--                        H4  canada.NGTL_GP_MMCF_Removed and .IsLegacySignConvention, the legacy proc
--                            patched ("(TCEnergy H4,");
--                        H5  DLP.merge_tcenergy, H6 DLP.merge_tcenergy_gpmmcf, each with its @CaughtUp
--                            OUTPUT parameter (procs created before 2026-12-18 lack it: re-run 005/006);
--                        H7  canada.V_TC_Energy_NGTL_Transport carries "(TCEnergy H7,";
--                        H7b vendor.v_TC_Energy_Gas_Day_Summary and canada.V_NGTL_GP_MMCF carry
--                            "(TCEnergy H7b,".
--                  The hotfixes are checked only when a row still has to be switched off.
-- RE-RUNNABLE      Yes. With the rows in scope already inactive it changes nothing and reports them.
-- REVERT           2026-12-18_MakoTcEnergySwitchBack.sql (per step: disables the step first, then
--                  re-activates its rows).
-- =====================================================================================

SET IMPLICIT_TRANSACTIONS OFF;
SET NOCOUNT ON;
SET XACT_ABORT ON;
GO

-- ⚠ SETTING: 1 only if gate G-T1 passed (design §10 step 5; TC12).
DECLARE @IncludeGpMmcf BIT = 0;

DECLARE @Problems NVARCHAR(4000) = N'',
        @Bad      NVARCHAR(MAX),
        @ToChange INT            = 0,
        @Changed  INT,
        @Refused  BIT            = 0,
        @Report   NVARCHAR(MAX),
        @Msg      NVARCHAR(2048);

-- The legacy rows (verified 2026-12-18: all IsActive = 1). InScope: switched by this run.
DECLARE @Rows TABLE
(
    Id        INT           NOT NULL PRIMARY KEY,
    Name      NVARCHAR(200) NOT NULL,
    InScope   BIT           NOT NULL,
    WasActive BIT           NULL,
    NowActive BIT           NULL
);

INSERT INTO @Rows (Id, Name, InScope)
    VALUES (16, N'TC Energy Gas Day Summary', 1),
           (23, N'NGTL GP MMCF',              ISNULL(@IncludeGpMmcf, 0)),
           (24, N'TC Energy NGTL Transport',  1),
           (25, N'TC Energy NGTL Outages',    1);

-- What each earlier hotfix leaves behind. Kind: T table exists; P proc exists; C column Detail exists;
-- UX unique index Detail on the table; DF the module's text contains Detail; EP extended property Detail
-- on the object; OP the proc has OUTPUT BIT parameter Detail.
DECLARE @Need TABLE
(
    Hotfix     NVARCHAR(100) NOT NULL,
    Kind       VARCHAR(2)    NOT NULL,
    ObjectName NVARCHAR(256) NOT NULL,
    Detail     NVARCHAR(128) NULL
);

INSERT INTO @Need (Hotfix, Kind, ObjectName, Detail)
    VALUES (N'H1 2026-12-16_MakoTcEnergyGasDaySummary.sql',      'UX', N'vendor.TC_Energy_Gas_Day_Summary',              N'UX_TC_Energy_Gas_Day_Summary_NaturalKey'),
           (N'H1 2026-12-16_MakoTcEnergyGasDaySummary.sql',      'T',  N'vendor.TC_Energy_Gas_Day_Summary_Removed',      NULL),
           (N'H1 2026-12-16_MakoTcEnergyGasDaySummary.sql',      'DF', N'staging.usp_TC_Energy_Gas_Day_Summary_Process', N'(TCEnergy H1,'),
           (N'H2 2026-12-16_MakoTcEnergyNgtlE6M3.sql',           'C',  N'canada.TC_Energy_NGTL_E6M3',                    N'PublishedAt'),
           (N'H2 2026-12-16_MakoTcEnergyNgtlE6M3.sql',           'DF', N'staging.usp_TC_Energy_NGTL_E6M3_Process',       N'(TCEnergy H2,'),
           (N'H3 2026-12-16_MakoTcEnergyNgtlOutages.sql',        'EP', N'canada.TC_Energy_NGTL_Outages',                 N'DLP_L25_1_Corrected'),
           (N'H3 2026-12-16_MakoTcEnergyNgtlOutages.sql',        'DF', N'staging.usp_TC_Energy_NGTL_Outages_Process',    N'(TCEnergy H3,'),
           (N'H4 2026-12-16_MakoTcEnergyNgtlGpMmcf.sql',         'T',  N'canada.NGTL_GP_MMCF_Removed',                   NULL),
           (N'H4 2026-12-16_MakoTcEnergyNgtlGpMmcf.sql',         'C',  N'canada.NGTL_GP_MMCF',                           N'IsLegacySignConvention'),
           (N'H4 2026-12-16_MakoTcEnergyNgtlGpMmcf.sql',         'DF', N'staging.usp_NGTL_GP_MMCF_Process',              N'(TCEnergy H4,'),
           (N'H5 sql/TCEnergy/005_MergeTCEnergyToMako.sql',      'P',  N'DLP.merge_tcenergy',                            NULL),
           (N'H5 sql/TCEnergy/005_MergeTCEnergyToMako.sql',      'OP', N'DLP.merge_tcenergy',                            N'@CaughtUp'),
           (N'H6 sql/TCEnergy/006_MergeTCEnergyGpMmcfToMako.sql', 'P', N'DLP.merge_tcenergy_gpmmcf',                     NULL),
           (N'H6 sql/TCEnergy/006_MergeTCEnergyGpMmcfToMako.sql', 'OP', N'DLP.merge_tcenergy_gpmmcf',                    N'@CaughtUp'),
           (N'H7 2026-12-16_MakoTcEnergyViews.sql',              'DF', N'canada.V_TC_Energy_NGTL_Transport',             N'(TCEnergy H7,'),
           (N'H7b 2026-12-16_MakoTcEnergySignViews.sql',         'DF', N'vendor.v_TC_Energy_Gas_Day_Summary',            N'(TCEnergy H7b,'),
           (N'H7b 2026-12-16_MakoTcEnergySignViews.sql',         'DF', N'canada.V_NGTL_GP_MMCF',                         N'(TCEnergy H7b,');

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
    WHERE r.InScope = 1
      AND r.WasActive = 1;

-- The hotfixes matter only when something is still to be switched off.
IF (@ToChange > 0)
    BEGIN
        SET @Bad = NULL;

        SELECT @Bad = STRING_AGG(CAST(CONCAT(n.Hotfix, N': ', n.ObjectName, ISNULL(N' ' + n.Detail, N'')) AS NVARCHAR(MAX)), N'; ')
            FROM @Need AS n
            WHERE (n.Kind = 'T' AND OBJECT_ID(n.ObjectName, N'U') IS NULL)
               OR (n.Kind = 'P' AND OBJECT_ID(n.ObjectName, N'P') IS NULL)
               OR (n.Kind = 'C' AND COL_LENGTH(n.ObjectName, n.Detail) IS NULL)
               OR (n.Kind = 'UX'
                   AND NOT EXISTS (
                           SELECT 1
                               FROM sys.indexes AS i
                               WHERE i.object_id = OBJECT_ID(n.ObjectName, N'U')
                                 AND i.name COLLATE DATABASE_DEFAULT = n.Detail
                                 AND i.is_unique = 1
                       ))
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

        RAISERROR(N'TCEnergy SwitchLegacyOff refused, nothing changed:%s', 16, 1, @Problems);
    END
ELSE IF (@ToChange = 0)
    BEGIN
        PRINT N'TCEnergy SwitchLegacyOff: the rows in scope are already inactive; nothing to change.';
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
                WHERE r.InScope = 1
                  AND a.IsActive = 1;

            SET @Changed = @@ROWCOUNT;

            IF (@Changed <> @ToChange)
                BEGIN
                    SET @Msg = CONCAT(N'switched off ', @Changed, N' row(s) where ', @ToChange, N' were expected; rolling back.');
                    THROW 51790, @Msg, 1;
                END

            COMMIT TRANSACTION;

            PRINT CONCAT(N'TCEnergy SwitchLegacyOff: ', @Changed, N' legacy row(s) switched off. Next: 2026-12-18_MakoTcEnergySwitchDlpOn.sql with @IncludeGpMmcf = ',
                         ISNULL(@IncludeGpMmcf, 0), N'.');
        END TRY
        BEGIN CATCH
            -- Only this script's own transaction can be open here: it refused to start inside one.
            IF (XACT_STATE() <> 0)
                BEGIN
                    ROLLBACK TRANSACTION;
                END

            SET @Refused = 1;
            SET @Msg = CONCAT(N'TCEnergy SwitchLegacyOff FAILED (', ERROR_NUMBER(), N'): ', ERROR_MESSAGE(), N' Rolled back; nothing changed.');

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
                                        CASE WHEN ISNULL(r.WasActive, 0) <> ISNULL(r.NowActive, 0) THEN N'   (changed)' ELSE N'' END,
                                        CASE WHEN r.InScope = 0 THEN N'   (not in scope: @IncludeGpMmcf = 0)' ELSE N'' END) AS NVARCHAR(MAX)), NCHAR(10))
                    WITHIN GROUP (ORDER BY r.Id)
    FROM @Rows AS r;

PRINT CONCAT(N'TCEnergy SwitchLegacyOff - before -> after:', NCHAR(10), @Report);

IF (ISNULL(@IncludeGpMmcf, 0) = 0)
    BEGIN
        PRINT N'TCEnergy SwitchLegacyOff: #23 (row 23) stays on the legacy until gate G-T1 passes (TC12). Then re-run this script and SwitchDlpOn with @IncludeGpMmcf = 1.';
    END

IF (@Refused = 1)
    BEGIN
        SET NOEXEC ON;
    END
GO

SET NOEXEC OFF;
GO
