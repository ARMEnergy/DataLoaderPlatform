USE [master];
GO

-- =====================================================================================
-- TCEnergy 001 - database, [arm] schema, loader access, tables, reference seeds
--
-- WHERE IT RUNS    ARMH-OPSDB01 (DEV first). It starts in [master], creates [TCEnergy] if it
--                  is missing, checks its collation, then switches to [TCEnergy].
-- WHAT IT CHANGES  * database TCEnergy, COLLATE SQL_Latin1_General_CP1_CI_AS: Mako's collation
--                    (design P5), so Mako.DLP.merge_tcenergy[_gpmmcf] compare strings across the
--                    two databases with no COLLATE clause;
--                  * schema [arm]; database user ARM\sqltask_svc in db_owner (it runs every
--                    DataLoaderPlatform loader, and is db_owner in every loader database);
--                  * data tables   arm.GdsrDay, arm.GdsrValue (legacy #16/#23 source),
--                                  arm.DopVersion, arm.DopValue (legacy #24),
--                                  arm.ChartDay (legacy #25);
--                  * log tables    arm.ChartFileLoad, arm.StageHold;
--                  * stage tables  arm.GdsrValue_Stage, arm.DopValue_Stage, arm.ChartDay_Stage;
--                  * reference     arm.GdsrField, arm.GdsrFieldSign, arm.DopArea - seeded below
--                                  with re-runnable MERGEs (they converge on the seed; rows the
--                                  seed does not know are kept);
--                  * TC13 switch   arm.GpMmcfLegacyKeepAsOf - shipped EMPTY (see its comment).
-- ORDER (§10)      Step 2: 001 -> 002 -> 003 -> 004, BEFORE the release that puts TCEnergy in
--                  Platform:EnabledLoaders. Add the database to the backup plan afterwards.
-- RE-RUNNABLE      Every object is creation-guarded; re-running never alters an existing table.
--                  A shape change needs its own hotfix (a TVP change also needs the procs that
--                  use the type dropped first). The seeds are re-applied on every run.
-- REVERT           999_DropTCEnergyObjects.sql drops the arm objects (guarded). Dropping the
--                  database itself is a DBA step, by hand.
--
-- Table rules (design §8, P5): natural-key clustered PK, key columns NOT NULL, no surrogate
-- Id (Mako keeps its own), and three loader columns that are never part of a TVP:
--   IsDeleted      tombstone (only arm.GdsrValue and arm.ChartDay ever set it). The Mako merge
--                  turns a chart tombstone into a DELETE.
--   ModifiedAtUtc  stamped by arm.usp_Apply_<T> ONLY on insert, content change, tombstone or
--                  revive. Indexed: the merge procs find touched days by seeking it (§8.4).
--   CreatedAtUtc   set on insert, never updated.
-- Vendor instants are Central DATETIMEOFFSET(0) (design §3.1); the loader's own stamps are UTC
-- DATETIME2(3), which is the merge contract (Mako dlp_last_update is DATETIME2(3) too).
--
-- Design: docs/design/TCEnergy.md §3, §7.4, §8 (facts §13a). Vendor facts: docs/apis/TCEnergy.md.
-- =====================================================================================

IF (DB_ID(N'TCEnergy') IS NULL)
    BEGIN
        CREATE DATABASE [TCEnergy] COLLATE SQL_Latin1_General_CP1_CI_AS;
    END
GO

-- A pre-existing TCEnergy database with another collation would make every cross-database
-- string comparison in the Mako merge procs fail. Stop rather than build on it.
IF (CONVERT(NVARCHAR(128), DATABASEPROPERTYEX(N'TCEnergy', 'Collation')) <> N'SQL_Latin1_General_CP1_CI_AS')
    BEGIN
        RAISERROR(N'001 refused: database TCEnergy exists with a collation other than SQL_Latin1_General_CP1_CI_AS (Mako''s). Nothing else was changed.', 16, 1);
        SET NOEXEC ON;
    END
GO

USE [TCEnergy];
GO

IF (SCHEMA_ID(N'arm') IS NULL)
    BEGIN
        EXEC (N'CREATE SCHEMA arm AUTHORIZATION dbo');
    END
GO

IF (DATABASE_PRINCIPAL_ID(N'ARM\sqltask_svc') IS NULL)
    BEGIN
        CREATE USER [ARM\sqltask_svc] FOR LOGIN [ARM\sqltask_svc];
    END
GO

IF (ISNULL(IS_ROLEMEMBER(N'db_owner', N'ARM\sqltask_svc'), 0) = 0)
    BEGIN
        ALTER ROLE [db_owner] ADD MEMBER [ARM\sqltask_svc];
    END
GO

-- =====================================================================================
-- Reference tables (created first: the data tables reference them)
-- =====================================================================================

-- -------------------------------------------------------------------------------------
-- arm.GdsrField - one row per GDSR field: the 23 `volume` keys plus the pseudo-field
-- linepackChange (data.linepackChange, stored in GdsrValue.Volume). Every arm->Mako rule for
-- #16 and #23 reads it (design §8.1, §9.3, §9.4). The mapping strings are the verified Mako
-- catalog values (§13a item 1): 23 PascalCase MakoCategory values (#16) and 21 GpMmcfLabel
-- values (#23) with no trailing spaces.
--   IsVolume         1 = 10^3m^3 quantity: #16 multiplies by 35.3147 (Mcf), #23 by 35.30096/1000
--   IsRequired       1 = the apply fails (51602) if the field is not staged
--   InEightProrated  1 = the field exists in the eight/prorated blocks (15 of 23)
--   GpMmcfScale      0 = MMcf, ROUND(x * 35.30096 / 1000, 0); 1 = TJ, ROUND(x, 1) (§9.4)
--   GpMmcfFromGasDay first gas day the #23 label is derived for (Willow Valley: 2024-07-01)
-- An unknown vendor field is stored in arm.GdsrValue but reaches Mako only once a row here
-- names it (§7.3). After a mapping change, re-stamp the affected days (support runbook).
-- -------------------------------------------------------------------------------------
IF (OBJECT_ID(N'arm.GdsrField', N'U') IS NULL)
    BEGIN
        CREATE TABLE arm.GdsrField
        (
            Field            VARCHAR(40)  NOT NULL,
            Unit             VARCHAR(12)  NOT NULL,
            IsVolume         BIT          NOT NULL,
            IsRequired       BIT          NOT NULL,
            InEightProrated  BIT          NOT NULL,
            MakoCategory     VARCHAR(150) NULL,
            GpMmcfLabel      VARCHAR(150) NULL,
            GpMmcfScale      TINYINT      NULL,
            GpMmcfFromGasDay DATE         NULL,
            SortOrder        SMALLINT     NOT NULL,
            CONSTRAINT PK_GdsrField PRIMARY KEY CLUSTERED (Field),
            CONSTRAINT CK_GdsrField_GpMmcfScale CHECK (GpMmcfScale IN (0, 1)),
            CONSTRAINT CK_GdsrField_GpMmcfLabelScale CHECK ((GpMmcfLabel IS NULL AND GpMmcfScale IS NULL)
                                                         OR (GpMmcfLabel IS NOT NULL AND GpMmcfScale IS NOT NULL))
        );
    END
GO

MERGE INTO arm.GdsrField AS t
USING (
    VALUES ('fieldReceipts',               '10^3m^3/d', 1, 1, 0, 'FieldReceipts',               '***NGTL Field Receipts',          0, NULL,         1),
           ('groundBirchEast',             '10^3m^3/d', 1, 1, 1, 'GroundBirchEast',             'GROUNDBIRCH EAST',                0, NULL,         2),
           ('gordondaleBorder',            '10^3m^3/d', 1, 1, 1, 'GordondaleBorder',            'GORDONDALE BORDER',               0, NULL,         3),
           ('totalReceipts',               '10^3m^3/d', 1, 1, 1, 'TotalReceipts',               'Total NGTL Receipts',             0, NULL,         4),
           ('storageReceipts',             '10^3m^3/d', 1, 1, 1, 'StorageReceipts',             'Total Storage Receipts',          0, NULL,         5),
           ('storageDeliveries',           '10^3m^3/d', 1, 1, 1, 'StorageDeliveries',           'Total Storage Deliveries',        0, NULL,         6),
           ('netStorage',                  '10^3m^3/d', 1, 1, 1, 'NetStorage',                  '**Total Net Storage',             0, NULL,         7),
           ('endDayLinepack',              '10^3m^3',   1, 1, 0, 'EndDayLinepack',              'End of Day Linepack',             0, NULL,         8),
           ('linepackRateOfChange',        '10^3m^3/d', 1, 1, 0, 'LinepackRateOfChange',        'Linepack Rate of Change',         0, NULL,         9),
           ('linepackTarget',              '10^3m^3',   1, 1, 0, 'LinepackTarget',              'Linepack Target',                 0, NULL,        10),
           ('empressBorder',               '10^3m^3/d', 1, 1, 1, 'EmpressBorder',               'EMPRESS BORDER',                  0, NULL,        11),
           ('mcneilBorder',                '10^3m^3/d', 1, 1, 1, 'McneilBorder',                'MCNEILL BORDER',                  0, NULL,        12),
           ('albertaBorder',               '10^3m^3/d', 1, 1, 1, 'AlbertaBorder',               'ALBERTA-B.C. BDR',                0, NULL,        13),
           ('willowValley',                '10^3m^3/d', 1, 1, 1, 'WillowValley',                'WILLOW VALLEY INTERCONNECT',      0, '20240701', 14),
           ('otherBorders',                '10^3m^3/d', 1, 1, 1, 'OtherBorders',                '*OTHER BORDERS',                  0, NULL,        15),
           ('totalExportDeliveries',       '10^3m^3/d', 1, 1, 1, 'TotalExportDeliveries',       NULL,                              NULL, NULL,     16),
           ('intraprovincial',             '10^3m^3/d', 1, 1, 1, 'Intraprovincial',             'Intraprovincial',                 0, NULL,        17),
           ('totalStorageIntraprovincial', '10^3m^3/d', 1, 1, 1, 'TotalStorageIntraprovincial', 'Total Storage + Intraprovincial', 0, NULL,        18),
           ('totalDeliveries',             '10^3m^3/d', 1, 1, 1, 'TotalDeliveries',             'Total NGTL Deliveries',           0, NULL,        19),
           ('totalSDAccount',              'TJ',        0, 1, 0, 'TotalSDAccount',              'Total SD Account (TJ)',           1, NULL,        20),
           ('totalOBAAccount',             'TJ',        0, 1, 0, 'TotalOBAAccount',             'Total OBA Account (TJ)',          1, NULL,        21),
           ('toleranceMin',                '%',         0, 1, 0, 'ToleranceMin',                NULL,                              NULL, NULL,     22),
           ('toleranceMax',                '%',         0, 1, 0, 'ToleranceMax',                NULL,                              NULL, NULL,     23),
           ('linepackChange',              '10^3m^3',   1, 1, 0, NULL,                          'Linepack Change (Last 24 hours)', 0, NULL,        24)
) AS s (Field, Unit, IsVolume, IsRequired, InEightProrated, MakoCategory, GpMmcfLabel, GpMmcfScale, GpMmcfFromGasDay, SortOrder)
    ON t.Field = s.Field
WHEN MATCHED AND EXISTS (
        SELECT s.Unit COLLATE Latin1_General_BIN2, s.IsVolume, s.IsRequired, s.InEightProrated,
               s.MakoCategory COLLATE Latin1_General_BIN2, s.GpMmcfLabel COLLATE Latin1_General_BIN2,
               s.GpMmcfScale, CONVERT(DATE, s.GpMmcfFromGasDay, 112), s.SortOrder
        EXCEPT
        SELECT t.Unit, t.IsVolume, t.IsRequired, t.InEightProrated,
               t.MakoCategory, t.GpMmcfLabel,
               t.GpMmcfScale, t.GpMmcfFromGasDay, t.SortOrder
    ) THEN
    UPDATE SET
        t.Unit = s.Unit,
        t.IsVolume = s.IsVolume,
        t.IsRequired = s.IsRequired,
        t.InEightProrated = s.InEightProrated,
        t.MakoCategory = s.MakoCategory,
        t.GpMmcfLabel = s.GpMmcfLabel,
        t.GpMmcfScale = s.GpMmcfScale,
        t.GpMmcfFromGasDay = CONVERT(DATE, s.GpMmcfFromGasDay, 112),
        t.SortOrder = s.SortOrder
WHEN NOT MATCHED BY TARGET THEN
    INSERT (Field, Unit, IsVolume, IsRequired, InEightProrated, MakoCategory, GpMmcfLabel, GpMmcfScale, GpMmcfFromGasDay, SortOrder)
    VALUES (s.Field, s.Unit, s.IsVolume, s.IsRequired, s.InEightProrated, s.MakoCategory, s.GpMmcfLabel, s.GpMmcfScale,
            CONVERT(DATE, s.GpMmcfFromGasDay, 112), s.SortOrder);
GO

-- -------------------------------------------------------------------------------------
-- arm.GdsrFieldSign - ONE SIGN FACTOR PER (SOURCE, FIELD) (design §3.3, §13a item 2).
--   Source           'Json' (the GDSR JSON, feeds #16) or 'Html' (the HTML report, the
--                    convention of the legacy #23 rows). Html rows exist only for fields
--                    with an HTML label (21).
--   LegacySignFactor -1 = the field flips at gas day 2021-11-15; 1 = it does not;
--                    NULL = cannot be classified (TC11: willowValley, totalSDAccount,
--                    totalOBAAccount) and is never normalised.
-- One factor per field cannot serve both sources: storageReceipts is 1 in the JSON and -1 in
-- the HTML. Readers: arm.vw_Mako_NgtlGpMmcf (old-era Json -> Html conversion = Json x Html
-- when both are known, else 1) and the H7b hotfix, which generates the two Mako view flip
-- lists from this table (Json -> vendor.v_TC_Energy_Gas_Day_Summary, Html -> V_NGTL_GP_MMCF).
-- -------------------------------------------------------------------------------------
IF (OBJECT_ID(N'arm.GdsrFieldSign', N'U') IS NULL)
    BEGIN
        CREATE TABLE arm.GdsrFieldSign
        (
            Source           VARCHAR(4)  NOT NULL,
            Field            VARCHAR(40) NOT NULL,
            LegacySignFactor SMALLINT    NULL,
            CONSTRAINT PK_GdsrFieldSign PRIMARY KEY CLUSTERED (Source, Field),
            CONSTRAINT CK_GdsrFieldSign_Source CHECK (Source IN ('Json', 'Html')),
            CONSTRAINT CK_GdsrFieldSign_Factor CHECK (LegacySignFactor IN (-1, 1)),
            CONSTRAINT FK_GdsrFieldSign_GdsrField FOREIGN KEY (Field) REFERENCES arm.GdsrField (Field)
        );
    END
GO

MERGE INTO arm.GdsrFieldSign AS t
USING (
    VALUES ('Json', 'empressBorder',               -1),
           ('Json', 'mcneilBorder',                -1),
           ('Json', 'albertaBorder',               -1),
           ('Json', 'otherBorders',                -1),
           ('Json', 'intraprovincial',             -1),
           ('Json', 'totalStorageIntraprovincial', -1),
           ('Json', 'totalDeliveries',             -1),
           ('Json', 'storageDeliveries',           -1),
           ('Json', 'groundBirchEast',             -1),
           ('Json', 'gordondaleBorder',            -1),
           ('Json', 'netStorage',                  -1),
           ('Json', 'totalExportDeliveries',       -1),
           ('Json', 'storageReceipts',              1),   -- positive in both eras in the JSON (29/29 cells)
           ('Json', 'fieldReceipts',                1),
           ('Json', 'totalReceipts',                1),
           ('Json', 'endDayLinepack',               1),
           ('Json', 'linepackTarget',               1),
           ('Json', 'linepackChange',               1),
           ('Json', 'linepackRateOfChange',         1),
           ('Json', 'toleranceMin',                 1),
           ('Json', 'toleranceMax',                 1),
           ('Json', 'willowValley',                 NULL),   -- TC11: cannot classify
           ('Json', 'totalSDAccount',               NULL),   -- TC11
           ('Json', 'totalOBAAccount',              NULL),   -- TC11
           ('Html', 'empressBorder',               -1),
           ('Html', 'mcneilBorder',                -1),
           ('Html', 'albertaBorder',               -1),
           ('Html', 'otherBorders',                -1),
           ('Html', 'intraprovincial',             -1),
           ('Html', 'totalStorageIntraprovincial', -1),
           ('Html', 'totalDeliveries',             -1),
           ('Html', 'storageDeliveries',           -1),
           ('Html', 'groundBirchEast',             -1),
           ('Html', 'gordondaleBorder',            -1),
           ('Html', 'netStorage',                  -1),
           ('Html', 'storageReceipts',             -1),   -- the HTML flips (564 - / 0 + old; 1,161 + / 0 - new)
           ('Html', 'fieldReceipts',                1),
           ('Html', 'totalReceipts',                1),
           ('Html', 'endDayLinepack',               1),
           ('Html', 'linepackTarget',               1),
           ('Html', 'linepackChange',               1),
           ('Html', 'linepackRateOfChange',         1),
           ('Html', 'willowValley',                 NULL),   -- TC11
           ('Html', 'totalSDAccount',               NULL),   -- TC11
           ('Html', 'totalOBAAccount',              NULL)    -- TC11
) AS s (Source, Field, LegacySignFactor)
    ON  t.Source = s.Source
    AND t.Field = s.Field
WHEN MATCHED AND EXISTS (
        SELECT s.LegacySignFactor
        EXCEPT
        SELECT t.LegacySignFactor
    ) THEN
    UPDATE SET
        t.LegacySignFactor = s.LegacySignFactor
WHEN NOT MATCHED BY TARGET THEN
    INSERT (Source, Field, LegacySignFactor)
    VALUES (s.Source, s.Field, s.LegacySignFactor);
GO

-- -------------------------------------------------------------------------------------
-- arm.DopArea - the six DOP areas (API §5.2). The vendor key `neda` is displayed as OSDA by
-- the vendor's page and history file (L24-4); Mako's columns keep the Neda* prefix.
-- -------------------------------------------------------------------------------------
IF (OBJECT_ID(N'arm.DopArea', N'U') IS NULL)
    BEGIN
        CREATE TABLE arm.DopArea
        (
            Area         VARCHAR(12) NOT NULL,
            DisplayLabel VARCHAR(30) NOT NULL,
            MakoPrefix   VARCHAR(20) NOT NULL,
            SortOrder    TINYINT     NOT NULL,
            CONSTRAINT PK_DopArea PRIMARY KEY CLUSTERED (Area)
        );
    END
GO

MERGE INTO arm.DopArea AS t
USING (
    VALUES ('egat',        'East Gate',    'Egat',        1),
           ('foothillsSk', 'Foothills SK', 'FoothillsSk', 2),
           ('wgat',        'West Gate',    'Wgat',        3),
           ('foothillsBc', 'Foothills BC', 'FoothillsBc', 4),
           ('neda',        'OSDA',         'Neda',        5),
           ('usjr',        'Greater USJR', 'Usjr',        6)
) AS s (Area, DisplayLabel, MakoPrefix, SortOrder)
    ON t.Area = s.Area
WHEN MATCHED AND EXISTS (
        SELECT s.DisplayLabel COLLATE Latin1_General_BIN2, s.MakoPrefix COLLATE Latin1_General_BIN2, s.SortOrder
        EXCEPT
        SELECT t.DisplayLabel, t.MakoPrefix, t.SortOrder
    ) THEN
    UPDATE SET
        t.DisplayLabel = s.DisplayLabel,
        t.MakoPrefix = s.MakoPrefix,
        t.SortOrder = s.SortOrder
WHEN NOT MATCHED BY TARGET THEN
    INSERT (Area, DisplayLabel, MakoPrefix, SortOrder)
    VALUES (s.Area, s.DisplayLabel, s.MakoPrefix, s.SortOrder);
GO

-- -------------------------------------------------------------------------------------
-- arm.GpMmcfLegacyKeepAsOf - THE TC13 SWITCH (design §16 TC13, decided by the owner 2026-12-17).
--
-- ⚠ Shipped EMPTY = TC13 as decided: on #23's version-difference days the merge overwrites the
--   legacy HTML values with the JSON final's values (decision C, derived per T1).
--   The owner signs off gate G-T1's VERSION_DAY list (004) at the switch.
--
-- Kept as a per-date override. Freezing a legacy value (the rejected alternative, or one day the
-- owner pulls from G-T1's list) is ONE change, with no DDL and no redeploy:
--   insert the as-of dates (Mako canada.NGTL_GP_MMCF.ReportDate = gas day + 1) to keep, e.g.
--     INSERT INTO arm.GpMmcfLegacyKeepAsOf (ReportDate, Reason)
--         VALUES ('2025-04-02', 'TC13: keep legacy HTML (G-T1 VERSION day)');
--   arm.vw_Mako_NgtlGpMmcf then omits those as-of dates, so DLP.merge_tcenergy_gpmmcf never
--   writes them (it never deletes), and arm.usp_CompareArmToMako excludes them on both sides.
--   ⚠ Fill it BEFORE the switch catch-up (§10 step 8): a value the merge has already
--   overwritten is not restored by adding its date here afterwards.
-- -------------------------------------------------------------------------------------
IF (OBJECT_ID(N'arm.GpMmcfLegacyKeepAsOf', N'U') IS NULL)
    BEGIN
        CREATE TABLE arm.GpMmcfLegacyKeepAsOf
        (
            ReportDate DATE         NOT NULL,   -- as-of date (gas day + 1), as Mako #23 keys it
            Reason     VARCHAR(200) NOT NULL,
            AddedAtUtc DATETIME2(3) NOT NULL CONSTRAINT DF_GpMmcfLegacyKeepAsOf_AddedAtUtc DEFAULT (SYSUTCDATETIME()),
            CONSTRAINT PK_GpMmcfLegacyKeepAsOf PRIMARY KEY CLUSTERED (ReportDate),
            -- Only the derived range can be kept: as-of 2019-01-01..2021-09-10 is legacy-only anyway.
            CONSTRAINT CK_GpMmcfLegacyKeepAsOf_ReportDate CHECK (ReportDate >= CONVERT(DATE, '20210911', 112))
        );
    END
GO

-- =====================================================================================
-- GDSR (legacy #16 and, derived, #23)
-- =====================================================================================

-- -------------------------------------------------------------------------------------
-- arm.GdsrDay - one row per gas day: the version header (§8.1). Texts keep the vendor's
-- full-precision stamps (asofDay carries microseconds; the typed column truncates them).
-- IsLegacySignConvention is certain: gas days <= 2021-11-14 use the old convention (T2).
-- -------------------------------------------------------------------------------------
IF (OBJECT_ID(N'arm.GdsrDay', N'U') IS NULL)
    BEGIN
        CREATE TABLE arm.GdsrDay
        (
            GasDay                   DATE              NOT NULL,
            AsOf                     DATETIMEOFFSET(0) NOT NULL,   -- asofDay, Alberta -> Central (§3.1)
            AsOfText                 VARCHAR(32)       NOT NULL,   -- as published
            ToleranceLastChanged     DATETIMEOFFSET(0) NOT NULL,
            ToleranceLastChangedText VARCHAR(32)       NOT NULL,   -- as published
            IsLegacySignConvention   AS CONVERT(BIT, CASE WHEN GasDay < CONVERT(DATE, '20211115', 112) THEN 1 ELSE 0 END) PERSISTED,
            IsDeleted                BIT               NOT NULL CONSTRAINT DF_GdsrDay_IsDeleted DEFAULT (0),
            ModifiedAtUtc            DATETIME2(3)      NOT NULL CONSTRAINT DF_GdsrDay_ModifiedAtUtc DEFAULT (SYSUTCDATETIME()),
            CreatedAtUtc             DATETIME2(3)      NOT NULL CONSTRAINT DF_GdsrDay_CreatedAtUtc DEFAULT (SYSUTCDATETIME()),
            CONSTRAINT PK_GdsrDay PRIMARY KEY CLUSTERED (GasDay)
        );
    END
GO

IF (NOT EXISTS (
        SELECT 1
            FROM sys.indexes
            WHERE object_id = OBJECT_ID(N'arm.GdsrDay')
              AND name = N'IX_GdsrDay_ModifiedAtUtc'
    ))
    BEGIN
        CREATE NONCLUSTERED INDEX IX_GdsrDay_ModifiedAtUtc
            ON arm.GdsrDay (ModifiedAtUtc);
    END
GO

-- -------------------------------------------------------------------------------------
-- arm.GdsrValue - long: 24 rows a gas day (23 volume keys + linepackChange), ~46k at full
-- history. Six value columns: the volume / prorated / eight blocks and their `difference`
-- counterparts. The 8 fields absent from eight/prorated are NULL there, never 0 (L16-2).
-- Values are the published JSON numbers rounded half away from zero to 6 decimals (§7.3).
-- No FK to arm.GdsrField: an unknown vendor field is stored too.
-- -------------------------------------------------------------------------------------
IF (OBJECT_ID(N'arm.GdsrValue', N'U') IS NULL)
    BEGIN
        CREATE TABLE arm.GdsrValue
        (
            GasDay             DATE          NOT NULL,
            Field              VARCHAR(40)   NOT NULL,
            Volume             DECIMAL(19,6) NULL,
            Prorated           DECIMAL(19,6) NULL,
            Eight              DECIMAL(19,6) NULL,   -- D+1's 08:00 nominations, stored under D (§3.2)
            VolumeDifference   DECIMAL(19,6) NULL,
            ProratedDifference DECIMAL(19,6) NULL,
            EightDifference    DECIMAL(19,6) NULL,
            IsDeleted          BIT           NOT NULL CONSTRAINT DF_GdsrValue_IsDeleted DEFAULT (0),
            ModifiedAtUtc      DATETIME2(3)  NOT NULL CONSTRAINT DF_GdsrValue_ModifiedAtUtc DEFAULT (SYSUTCDATETIME()),
            CreatedAtUtc       DATETIME2(3)  NOT NULL CONSTRAINT DF_GdsrValue_CreatedAtUtc DEFAULT (SYSUTCDATETIME()),
            CONSTRAINT PK_GdsrValue PRIMARY KEY CLUSTERED (GasDay, Field)
        );
    END
GO

IF (NOT EXISTS (
        SELECT 1
            FROM sys.indexes
            WHERE object_id = OBJECT_ID(N'arm.GdsrValue')
              AND name = N'IX_GdsrValue_ModifiedAtUtc'
    ))
    BEGIN
        CREATE NONCLUSTERED INDEX IX_GdsrValue_ModifiedAtUtc
            ON arm.GdsrValue (ModifiedAtUtc);
    END
GO

-- =====================================================================================
-- DOP (legacy #24)
-- =====================================================================================

-- -------------------------------------------------------------------------------------
-- arm.DopVersion - one row per DISTINCT version of a scheduled date (T3, R1), keyed by the
-- SHA-256 of the 24 canonical texts (§7.3). Polling (SeenInJson) is the primary record; the
-- vendor's history file (SeenInHistory, HistoryOrdinal = the version's last position within
-- its date in file order) only supplements it. The "latest version" of a date is the
-- JSON-seen one with the greatest LastPublishedAt, else the history-only one with the
-- greatest HistoryOrdinal (§9.5).
-- -------------------------------------------------------------------------------------
IF (OBJECT_ID(N'arm.DopVersion', N'U') IS NULL)
    BEGIN
        CREATE TABLE arm.DopVersion
        (
            ScheduledDate    DATE              NOT NULL,
            ContentHash      BINARY(32)        NOT NULL,
            FirstPublishedAt DATETIMEOFFSET(0) NULL,   -- HTTP Last-Modified (real GMT), stored Central
            LastPublishedAt  DATETIMEOFFSET(0) NULL,
            LastETag         VARCHAR(100)      NULL,
            SeenInJson       BIT               NOT NULL CONSTRAINT DF_DopVersion_SeenInJson DEFAULT (0),
            SeenInHistory    BIT               NOT NULL CONSTRAINT DF_DopVersion_SeenInHistory DEFAULT (0),
            HistoryOrdinal   SMALLINT          NULL,
            DashGasDay       NVARCHAR(50)      NULL,
            DashMessage      NVARCHAR(1000)    NULL,
            IsDeleted        BIT               NOT NULL CONSTRAINT DF_DopVersion_IsDeleted DEFAULT (0),
            ModifiedAtUtc    DATETIME2(3)      NOT NULL CONSTRAINT DF_DopVersion_ModifiedAtUtc DEFAULT (SYSUTCDATETIME()),
            CreatedAtUtc     DATETIME2(3)      NOT NULL CONSTRAINT DF_DopVersion_CreatedAtUtc DEFAULT (SYSUTCDATETIME()),
            CONSTRAINT PK_DopVersion PRIMARY KEY CLUSTERED (ScheduledDate, ContentHash)
        );
    END
GO

IF (NOT EXISTS (
        SELECT 1
            FROM sys.indexes
            WHERE object_id = OBJECT_ID(N'arm.DopVersion')
              AND name = N'IX_DopVersion_ScheduledDate_LastPublishedAt'
    ))
    BEGIN
        CREATE NONCLUSTERED INDEX IX_DopVersion_ScheduledDate_LastPublishedAt
            ON arm.DopVersion (ScheduledDate, LastPublishedAt);
    END
GO

IF (NOT EXISTS (
        SELECT 1
            FROM sys.indexes
            WHERE object_id = OBJECT_ID(N'arm.DopVersion')
              AND name = N'IX_DopVersion_ModifiedAtUtc'
    ))
    BEGIN
        CREATE NONCLUSTERED INDEX IX_DopVersion_ModifiedAtUtc
            ON arm.DopVersion (ModifiedAtUtc);
    END
GO

-- -------------------------------------------------------------------------------------
-- arm.DopValue - 24 rows per version: 6 areas x 4 metrics (CGD, CGDFT, CGDIT, NGD).
-- RawText as published; CanonicalText = NBSP -> space, whitespace runs collapsed, trimmed
-- ('' = blank = unrestricted); Value = the leading number or NULL; rows of an existing hash
-- never change (§7.4). NVARCHAR(200): the longest value is 62 characters (§13a item 11).
-- -------------------------------------------------------------------------------------
IF (OBJECT_ID(N'arm.DopValue', N'U') IS NULL)
    BEGIN
        CREATE TABLE arm.DopValue
        (
            ScheduledDate  DATE          NOT NULL,
            ContentHash    BINARY(32)    NOT NULL,
            Area           VARCHAR(12)   NOT NULL,
            Metric         VARCHAR(8)    NOT NULL,
            RawText        NVARCHAR(200) NOT NULL,
            CanonicalText  NVARCHAR(200) NOT NULL,
            Value          DECIMAL(12,3) NULL,
            IsUnrestricted BIT           NOT NULL,
            IsDeleted      BIT           NOT NULL CONSTRAINT DF_DopValue_IsDeleted DEFAULT (0),
            ModifiedAtUtc  DATETIME2(3)  NOT NULL CONSTRAINT DF_DopValue_ModifiedAtUtc DEFAULT (SYSUTCDATETIME()),
            CreatedAtUtc   DATETIME2(3)  NOT NULL CONSTRAINT DF_DopValue_CreatedAtUtc DEFAULT (SYSUTCDATETIME()),
            CONSTRAINT PK_DopValue PRIMARY KEY CLUSTERED (ScheduledDate, ContentHash, Area, Metric),
            CONSTRAINT CK_DopValue_Metric CHECK (Metric IN ('CGD', 'CGDFT', 'CGDIT', 'NGD')),
            CONSTRAINT FK_DopValue_DopArea FOREIGN KEY (Area) REFERENCES arm.DopArea (Area)
        );
    END
GO

IF (NOT EXISTS (
        SELECT 1
            FROM sys.indexes
            WHERE object_id = OBJECT_ID(N'arm.DopValue')
              AND name = N'IX_DopValue_ModifiedAtUtc'
    ))
    BEGIN
        CREATE NONCLUSTERED INDEX IX_DopValue_ModifiedAtUtc
            ON arm.DopValue (ModifiedAtUtc);
    END
GO

-- =====================================================================================
-- Chart (legacy #25)
-- =====================================================================================

-- -------------------------------------------------------------------------------------
-- arm.ChartDay - one row per gas day of the vendor's rolling window, 26 vendor columns in
-- CSV order (API §6.1). Volumes 10^3m^3/d; FT-D TJ/d; heat value GJ/10^3m^3 - all as
-- published (L25-1). Descriptions as published, leading space and ";  " joins included.
-- Rows before the file's window are never touched (L25-3).
-- -------------------------------------------------------------------------------------
IF (OBJECT_ID(N'arm.ChartDay', N'U') IS NULL)
    BEGIN
        CREATE TABLE arm.ChartDay
        (
            GasDay                DATE          NOT NULL,
            UsjrActualFlow        DECIMAL(19,3) NULL,
            UsjrBaseCapability    DECIMAL(19,3) NULL,
            UsjrOutageCapability  DECIMAL(19,3) NULL,
            UsjrImpact            DECIMAL(19,3) NULL,
            UsjrOutageDescription NVARCHAR(500) NULL,
            UsjrAssumedHeatValue  DECIMAL(9,3)  NULL,
            AbBcFtD               DECIMAL(19,3) NULL,
            AbBcActualFlow        DECIMAL(19,3) NULL,
            AbBcBaseCapability    DECIMAL(19,3) NULL,
            AbBcOutageCapability  DECIMAL(19,3) NULL,
            AbBcImpact            DECIMAL(19,3) NULL,
            AbBcOutageDescription NVARCHAR(500) NULL,
            AbBcAssumedHeatValue  DECIMAL(9,3)  NULL,
            EgatFtD               DECIMAL(19,3) NULL,
            EgatActualFlow        DECIMAL(19,3) NULL,
            EgatBaseCapability    DECIMAL(19,3) NULL,
            EgatOutageCapability  DECIMAL(19,3) NULL,
            EgatImpact            DECIMAL(19,3) NULL,
            EgatOutageDescription NVARCHAR(500) NULL,
            EgatAssumedHeatValue  DECIMAL(9,3)  NULL,
            OsdaActualFlow        DECIMAL(19,3) NULL,
            OsdaBaseCapability    DECIMAL(19,3) NULL,
            OsdaOutageCapability  DECIMAL(19,3) NULL,
            OsdaImpact            DECIMAL(19,3) NULL,
            OsdaOutageDescription NVARCHAR(500) NULL,
            OsdaAssumedHeatValue  DECIMAL(9,3)  NULL,
            IsDeleted             BIT           NOT NULL CONSTRAINT DF_ChartDay_IsDeleted DEFAULT (0),
            ModifiedAtUtc         DATETIME2(3)  NOT NULL CONSTRAINT DF_ChartDay_ModifiedAtUtc DEFAULT (SYSUTCDATETIME()),
            CreatedAtUtc          DATETIME2(3)  NOT NULL CONSTRAINT DF_ChartDay_CreatedAtUtc DEFAULT (SYSUTCDATETIME()),
            CONSTRAINT PK_ChartDay PRIMARY KEY CLUSTERED (GasDay)
        );
    END
GO

IF (NOT EXISTS (
        SELECT 1
            FROM sys.indexes
            WHERE object_id = OBJECT_ID(N'arm.ChartDay')
              AND name = N'IX_ChartDay_ModifiedAtUtc'
    ))
    BEGIN
        CREATE NONCLUSTERED INDEX IX_ChartDay_ModifiedAtUtc
            ON arm.ChartDay (ModifiedAtUtc);
    END
GO

-- -------------------------------------------------------------------------------------
-- arm.ChartFileLoad - one row per successful chart apply (§8.3). FileRows = the rows the
-- file held (the design's "Rows"; renamed to avoid the ROWS keyword). Validator check 3
-- reads the newest row.
-- -------------------------------------------------------------------------------------
IF (OBJECT_ID(N'arm.ChartFileLoad', N'U') IS NULL)
    BEGIN
        CREATE TABLE arm.ChartFileLoad
        (
            LoadedAtUtc DATETIME2(3)     NOT NULL,
            WindowFrom  DATE             NOT NULL,
            WindowTo    DATE             NOT NULL,
            FileRows    INT              NOT NULL,
            Inserted    INT              NOT NULL,
            Updated     INT              NOT NULL,
            Tombstoned  INT              NOT NULL,
            RunId       UNIQUEIDENTIFIER NULL,
            LoadToken   UNIQUEIDENTIFIER NOT NULL,
            CONSTRAINT PK_ChartFileLoad PRIMARY KEY CLUSTERED (LoadedAtUtc)
        );
    END
GO

-- =====================================================================================
-- Stage tables (P1). A unit stages under its own LoadToken; nothing reaches a data table
-- until arm.usp_Apply_<T> runs once for the whole token. Columns = the TVP columns of 002
-- in the same order, + LoadToken first and StagedAt last. arm.usp_Stage_<T> sweeps tokens
-- older than StaleStageHours (24 h) via StagedAt.
-- =====================================================================================
IF (OBJECT_ID(N'arm.GdsrValue_Stage', N'U') IS NULL)
    BEGIN
        CREATE TABLE arm.GdsrValue_Stage
        (
            LoadToken          UNIQUEIDENTIFIER NOT NULL,
            GasDay             DATE             NOT NULL,
            Field              VARCHAR(40)      NOT NULL,
            Volume             DECIMAL(19,6)    NULL,
            Prorated           DECIMAL(19,6)    NULL,
            Eight              DECIMAL(19,6)    NULL,
            VolumeDifference   DECIMAL(19,6)    NULL,
            ProratedDifference DECIMAL(19,6)    NULL,
            EightDifference    DECIMAL(19,6)    NULL,
            StagedAt           DATETIME2(3)     NOT NULL CONSTRAINT DF_GdsrValue_Stage_StagedAt DEFAULT (SYSUTCDATETIME()),
            CONSTRAINT PK_GdsrValue_Stage PRIMARY KEY CLUSTERED (LoadToken, GasDay, Field)
        );
    END
GO

IF (NOT EXISTS (
        SELECT 1
            FROM sys.indexes
            WHERE object_id = OBJECT_ID(N'arm.GdsrValue_Stage')
              AND name = N'IX_GdsrValue_Stage_StagedAt'
    ))
    BEGIN
        CREATE NONCLUSTERED INDEX IX_GdsrValue_Stage_StagedAt
            ON arm.GdsrValue_Stage (StagedAt);
    END
GO

-- HistoryOrdinal is NOT NULL here: arm.usp_Stage_DopValue stores the TVP's NULL (a JSON
-- version) as 0, so (ScheduledDate, HistoryOrdinal) identifies one file row - or the one JSON
-- version - and a repeated identical history row (same hash, another ordinal) can be staged.
IF (OBJECT_ID(N'arm.DopValue_Stage', N'U') IS NULL)
    BEGIN
        CREATE TABLE arm.DopValue_Stage
        (
            LoadToken      UNIQUEIDENTIFIER NOT NULL,
            ScheduledDate  DATE             NOT NULL,
            ContentHash    BINARY(32)       NOT NULL,
            HistoryOrdinal SMALLINT         NOT NULL,   -- 0 = JSON (NULL in the TVP)
            Area           VARCHAR(12)      NOT NULL,
            Metric         VARCHAR(8)       NOT NULL,
            RawText        NVARCHAR(200)    NOT NULL,
            CanonicalText  NVARCHAR(200)    NOT NULL,
            Value          DECIMAL(12,3)    NULL,
            IsUnrestricted BIT              NOT NULL,
            StagedAt       DATETIME2(3)     NOT NULL CONSTRAINT DF_DopValue_Stage_StagedAt DEFAULT (SYSUTCDATETIME()),
            CONSTRAINT PK_DopValue_Stage PRIMARY KEY CLUSTERED (LoadToken, ScheduledDate, HistoryOrdinal, Area, Metric)
        );
    END
GO

IF (NOT EXISTS (
        SELECT 1
            FROM sys.indexes
            WHERE object_id = OBJECT_ID(N'arm.DopValue_Stage')
              AND name = N'IX_DopValue_Stage_StagedAt'
    ))
    BEGIN
        CREATE NONCLUSTERED INDEX IX_DopValue_Stage_StagedAt
            ON arm.DopValue_Stage (StagedAt);
    END
GO

IF (OBJECT_ID(N'arm.ChartDay_Stage', N'U') IS NULL)
    BEGIN
        CREATE TABLE arm.ChartDay_Stage
        (
            LoadToken             UNIQUEIDENTIFIER NOT NULL,
            GasDay                DATE             NOT NULL,
            UsjrActualFlow        DECIMAL(19,3)    NULL,
            UsjrBaseCapability    DECIMAL(19,3)    NULL,
            UsjrOutageCapability  DECIMAL(19,3)    NULL,
            UsjrImpact            DECIMAL(19,3)    NULL,
            UsjrOutageDescription NVARCHAR(500)    NULL,
            UsjrAssumedHeatValue  DECIMAL(9,3)     NULL,
            AbBcFtD               DECIMAL(19,3)    NULL,
            AbBcActualFlow        DECIMAL(19,3)    NULL,
            AbBcBaseCapability    DECIMAL(19,3)    NULL,
            AbBcOutageCapability  DECIMAL(19,3)    NULL,
            AbBcImpact            DECIMAL(19,3)    NULL,
            AbBcOutageDescription NVARCHAR(500)    NULL,
            AbBcAssumedHeatValue  DECIMAL(9,3)     NULL,
            EgatFtD               DECIMAL(19,3)    NULL,
            EgatActualFlow        DECIMAL(19,3)    NULL,
            EgatBaseCapability    DECIMAL(19,3)    NULL,
            EgatOutageCapability  DECIMAL(19,3)    NULL,
            EgatImpact            DECIMAL(19,3)    NULL,
            EgatOutageDescription NVARCHAR(500)    NULL,
            EgatAssumedHeatValue  DECIMAL(9,3)     NULL,
            OsdaActualFlow        DECIMAL(19,3)    NULL,
            OsdaBaseCapability    DECIMAL(19,3)    NULL,
            OsdaOutageCapability  DECIMAL(19,3)    NULL,
            OsdaImpact            DECIMAL(19,3)    NULL,
            OsdaOutageDescription NVARCHAR(500)    NULL,
            OsdaAssumedHeatValue  DECIMAL(9,3)     NULL,
            StagedAt              DATETIME2(3)     NOT NULL CONSTRAINT DF_ChartDay_Stage_StagedAt DEFAULT (SYSUTCDATETIME()),
            CONSTRAINT PK_ChartDay_Stage PRIMARY KEY CLUSTERED (LoadToken, GasDay)
        );
    END
GO

IF (NOT EXISTS (
        SELECT 1
            FROM sys.indexes
            WHERE object_id = OBJECT_ID(N'arm.ChartDay_Stage')
              AND name = N'IX_ChartDay_Stage_StagedAt'
    ))
    BEGIN
        CREATE NONCLUSTERED INDEX IX_ChartDay_Stage_StagedAt
            ON arm.ChartDay_Stage (StagedAt);
    END
GO

-- -------------------------------------------------------------------------------------
-- arm.StageHold - one row per guard trip (51603). The apply proc rolls back, records the trip
-- here, then raises 51603; the loader KEEPS that token's stage rows for diagnosis. Only the
-- GDSR shrink guard and the chart horizon guard write here (the DOP apply never tombstones).
-- arm.usp_ValidateLoad reports recent trips. Stage rows are still swept after
-- StaleStageHours; this row stays as history.
-- -------------------------------------------------------------------------------------
IF (OBJECT_ID(N'arm.StageHold', N'U') IS NULL)
    BEGIN
        CREATE TABLE arm.StageHold
        (
            LoadToken         UNIQUEIDENTIFIER NOT NULL,
            TableName         SYSNAME          NOT NULL,
            Scope             NVARCHAR(400)    NOT NULL,
            LiveRows          INT              NOT NULL,   -- S: live rows in the scope
            StagedRows        INT              NOT NULL,   -- N: rows the read returned
            DeleteRows        INT              NOT NULL,   -- Del: live keys the apply would tombstone
            MaxDeleteFraction DECIMAL(9,6)     NOT NULL,
            HeldAtUtc         DATETIME2(3)     NOT NULL CONSTRAINT DF_StageHold_HeldAtUtc DEFAULT (SYSUTCDATETIME()),
            CONSTRAINT PK_StageHold PRIMARY KEY CLUSTERED (LoadToken)
        );
    END
GO

-- -------------------------------------------------------------------------------------
-- Seed check: the reference rows the design pins (§8.1, §3.3, §9.6). Reports only.
-- -------------------------------------------------------------------------------------
DECLARE @Fields     INT,
        @Category   INT,
        @Labels     INT,
        @JsonFlips  INT,
        @HtmlFlips  INT,
        @Areas      INT;

SELECT @Fields = COUNT(*),
       @Category = COUNT(MakoCategory),
       @Labels = COUNT(GpMmcfLabel)
    FROM arm.GdsrField;

SELECT @JsonFlips = COUNT(*)
    FROM arm.GdsrFieldSign AS s
        JOIN arm.GdsrField AS f
            ON f.Field = s.Field
    WHERE s.Source = 'Json'
      AND s.LegacySignFactor = -1
      AND f.MakoCategory IS NOT NULL;

SELECT @HtmlFlips = COUNT(*)
    FROM arm.GdsrFieldSign AS s
        JOIN arm.GdsrField AS f
            ON f.Field = s.Field
    WHERE s.Source = 'Html'
      AND s.LegacySignFactor = -1
      AND f.GpMmcfLabel IS NOT NULL;

SELECT @Areas = COUNT(*)
    FROM arm.DopArea;

IF (@Fields < 24 OR @Category < 23 OR @Labels < 21 OR @JsonFlips <> 12 OR @HtmlFlips <> 12 OR @Areas <> 6)
    BEGIN
        RAISERROR(N'001 seed check FAILED: GdsrField %d rows / %d categories / %d labels (expected >= 24 / 23 / 21), Json flips %d and Html flips %d (expected 12 / 12), DopArea %d (expected 6).',
                  16, 1, @Fields, @Category, @Labels, @JsonFlips, @HtmlFlips, @Areas);
    END
ELSE
    BEGIN
        PRINT CONCAT(N'001: seeds in place - GdsrField ', @Fields, N' (', @Category, N' #16 categories, ', @Labels,
                     N' #23 labels), Json/Html flip lists ', @JsonFlips, N'/', @HtmlFlips, N', DopArea ', @Areas, N'.');
    END
GO

SET NOEXEC OFF;
GO
