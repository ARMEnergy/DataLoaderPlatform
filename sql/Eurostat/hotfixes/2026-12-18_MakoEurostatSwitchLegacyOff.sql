USE [Mako];
GO

-- =====================================================================================
-- Eurostat - Mako: SWITCH 1 of 2 - stop the legacy API_Loader rows 37-41
-- (design §10 step 8, first bullet; rollback §9.7)
--
-- WHERE IT RUNS    ARMH-OPSDB01 / Mako. 🔒 PROD write: owner only.
-- ORDER (§10)      Step 8, a weekday after the legacy's 06:05 run has processed, or an evening:
--                    1. THIS script (legacy off);
--                    2. 2026-12-18_MakoEurostatSwitchDlpOn.sql (step on, catch-up);
--                    3. 2026-12-16_MakoEurostatGhostSweep.sql (H5).
--                  Before it, in this order: H1 2026-12-16_MakoEurostatTables.sql and H2
--                  2026-12-16_MakoEurostatChddRebuild.sql (both outside 06:00-07:00 Central), H3
--                  sql/Eurostat/005_MergeEurostatToMako.sql, H4 2026-12-16_MakoEurostatViews.sql.
-- WHAT IT CHANGES  ONE transaction: vendor.API_Info 37-41 IsActive -> 0 (only the rows still
--                  active). Nothing else. Prints the five rows before -> after.
-- GUARD            Refuses, changing nothing, if:
--                    * a transaction is already open in this session (the DBA's; left alone);
--                    * a row 37-41 is missing or carries another Name (an Id re-used);
--                    * a hotfix that must precede the stop has not completed, judged by what it
--                      leaves behind:
--                        H1  UX_<table>_NaturalKey and ESTAT.<table>_Removed on the four in-place
--                            tables; the four legacy procs patched ("(Eurostat H1," in their text);
--                        H2  ESTAT.nrg_chdd_m_Legacy, UX_nrg_chdd_m_NaturalKey, the chdd legacy proc
--                            patched ("(Eurostat H2,");
--                        H3  DLP.merge_eurostat with its @CaughtUp OUTPUT parameter (a proc created
--                            before 2026-12-18 lacks it: re-run sql/Eurostat/005);
--                        H4  the five ESTAT views carry "(Eurostat H4,".
--                  The hotfixes are checked only when a row still has to be switched off.
-- RE-RUNNABLE      Yes. With 37-41 already inactive it changes nothing and reports them.
-- REVERT           2026-12-18_MakoEurostatSwitchBack.sql (disables the step first, then
--                  re-activates 37-41).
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
    VALUES (37, N'Eurostat nrg_cb_gasm'),
           (38, N'Eurostat nrg_ti_gasm'),
           (39, N'Eurostat nrg_chdd_m'),
           (40, N'Eurostat nrg_cb_pem'),
           (41, N'Eurostat nrg_te_gasm');

-- What each earlier hotfix leaves behind. Kind: T table exists; P proc exists; UX unique index
-- Detail on the table; DF the module's text contains Detail; OP the proc has OUTPUT BIT parameter
-- Detail; C column Detail exists.
DECLARE @Need TABLE
(
    Hotfix     NVARCHAR(100) NOT NULL,
    Kind       VARCHAR(2)    NOT NULL,
    ObjectName NVARCHAR(256) NOT NULL,
    Detail     NVARCHAR(128) NULL
);

INSERT INTO @Need (Hotfix, Kind, ObjectName, Detail)
    VALUES (N'H1 2026-12-16_MakoEurostatTables.sql',      'UX', N'ESTAT.nrg_cb_gasm',                             N'UX_nrg_cb_gasm_NaturalKey'),
           (N'H1 2026-12-16_MakoEurostatTables.sql',      'UX', N'ESTAT.nrg_ti_gasm',                             N'UX_nrg_ti_gasm_NaturalKey'),
           (N'H1 2026-12-16_MakoEurostatTables.sql',      'UX', N'ESTAT.nrg_te_gasm',                             N'UX_nrg_te_gasm_NaturalKey'),
           (N'H1 2026-12-16_MakoEurostatTables.sql',      'UX', N'ESTAT.nrg_cb_pem',                              N'UX_nrg_cb_pem_NaturalKey'),
           (N'H1 2026-12-16_MakoEurostatTables.sql',      'T',  N'ESTAT.nrg_cb_gasm_Removed',                     NULL),
           (N'H1 2026-12-16_MakoEurostatTables.sql',      'T',  N'ESTAT.nrg_ti_gasm_Removed',                     NULL),
           (N'H1 2026-12-16_MakoEurostatTables.sql',      'T',  N'ESTAT.nrg_te_gasm_Removed',                     NULL),
           (N'H1 2026-12-16_MakoEurostatTables.sql',      'T',  N'ESTAT.nrg_cb_pem_Removed',                      NULL),
           (N'H1 2026-12-16_MakoEurostatTables.sql',      'DF', N'staging.usp_API_Eurostat_nrg_cb_gasm_Process',  N'(Eurostat H1,'),
           (N'H1 2026-12-16_MakoEurostatTables.sql',      'DF', N'staging.usp_API_Eurostat_nrg_ti_gasm_Process',  N'(Eurostat H1,'),
           (N'H1 2026-12-16_MakoEurostatTables.sql',      'DF', N'staging.usp_API_Eurostat_nrg_te_gasm_Process',  N'(Eurostat H1,'),
           (N'H1 2026-12-16_MakoEurostatTables.sql',      'DF', N'staging.usp_API_Eurostat_nrg_cb_pem_Process',   N'(Eurostat H1,'),
           (N'H2 2026-12-16_MakoEurostatChddRebuild.sql', 'T',  N'ESTAT.nrg_chdd_m_Legacy',                       NULL),
           (N'H2 2026-12-16_MakoEurostatChddRebuild.sql', 'UX', N'ESTAT.nrg_chdd_m',                              N'UX_nrg_chdd_m_NaturalKey'),
           (N'H2 2026-12-16_MakoEurostatChddRebuild.sql', 'DF', N'staging.usp_API_Eurostat_nrg_chdd_m_Process',   N'(Eurostat H2,'),
           (N'H3 sql/Eurostat/005_MergeEurostatToMako.sql', 'P',  N'DLP.merge_eurostat',                          NULL),
           (N'H3 sql/Eurostat/005_MergeEurostatToMako.sql', 'OP', N'DLP.merge_eurostat',                          N'@CaughtUp'),
           (N'H4 2026-12-16_MakoEurostatViews.sql',       'DF', N'ESTAT.v_nrg_cb_gasm',                           N'(Eurostat H4,'),
           (N'H4 2026-12-16_MakoEurostatViews.sql',       'DF', N'ESTAT.v_nrg_ti_gasm',                           N'(Eurostat H4,'),
           (N'H4 2026-12-16_MakoEurostatViews.sql',       'DF', N'ESTAT.v_nrg_te_gasm',                           N'(Eurostat H4,'),
           (N'H4 2026-12-16_MakoEurostatViews.sql',       'DF', N'ESTAT.v_nrg_cb_pem',                            N'(Eurostat H4,'),
           (N'H4 2026-12-16_MakoEurostatViews.sql',       'DF', N'ESTAT.v_nrg_chdd_m',                            N'(Eurostat H4,');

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

        RAISERROR(N'Eurostat SwitchLegacyOff refused, nothing changed:%s', 16, 1, @Problems);
    END
ELSE IF (@ToChange = 0)
    BEGIN
        PRINT N'Eurostat SwitchLegacyOff: vendor.API_Info 37-41 are already inactive; nothing to change.';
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

            PRINT CONCAT(N'Eurostat SwitchLegacyOff: ', @Changed, N' legacy row(s) switched off. Next: 2026-12-18_MakoEurostatSwitchDlpOn.sql.');
        END TRY
        BEGIN CATCH
            -- Only this script's own transaction can be open here: it refused to start inside one.
            IF (XACT_STATE() <> 0)
                BEGIN
                    ROLLBACK TRANSACTION;
                END

            SET @Refused = 1;
            SET @Msg = CONCAT(N'Eurostat SwitchLegacyOff FAILED (', ERROR_NUMBER(), N'): ', ERROR_MESSAGE(), N' Rolled back; nothing changed.');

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

PRINT CONCAT(N'Eurostat SwitchLegacyOff - before -> after:', NCHAR(10), @Report);

IF (@Refused = 1)
    BEGIN
        SET NOEXEC ON;
    END
GO

SET NOEXEC OFF;
GO
