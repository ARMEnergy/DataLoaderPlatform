USE [master];
GO

-- =====================================================================================
-- SoCalGas 001 - database, [arm] schema, loader access, reference seeds, tables
--
-- WHERE IT RUNS    ARMH-OPSDB01 (DEV first). It starts in [master], creates [SoCalGas] if it
--                  is missing, checks its collation, then switches to [SoCalGas].
-- WHAT IT CHANGES  * database SoCalGas, COLLATE SQL_Latin1_General_CP1_CI_AS: Mako's collation
--                    (design P5), so Mako.DLP.merge_socalgas joins the seed names to the Mako
--                    lookups with no COLLATE clause and the degree sign (0xB0) matches as stored;
--                  * schema [arm]; database user ARM\sqltask_svc in db_owner;
--                  * reference tables arm.DailyOpsRow (28), arm.MaintenancePoint (27),
--                    arm.ColumnRole (5), seeded by re-runnable MERGEs from the verified catalog
--                    (design §8.1, §13a item 6; docs/apis/SoCalGas.md §1.5, §2.4);
--                  * Daily Operations versions: arm.DailyOpsVersion, arm.DailyOpsValue (§8.2);
--                  * maintenance ledger: arm.LedgerCapacity, arm.LedgerEvent, arm.LedgerRead (§8.3);
--                  * stage tables arm.DailyOpsValue_Stage, arm.LedgerCell_Stage, arm.StageHold,
--                    and arm.VendorFloor (§8.5).
-- ORDER (§10)      Step 2: 001 -> 002 -> 003 -> 004, BEFORE the release that enables the loader.
--                  Add the database to the backup plan afterwards.
-- RE-RUNNABLE      Every object is creation-guarded; re-running never alters an existing table.
--                  The seed MERGEs insert missing rows and correct changed ones; they never delete.
-- REVERT           999_DropSoCalGasObjects.sql drops the arm objects (guarded). Dropping the
--                  database itself is a DBA step, by hand.
--
-- Table rules (P5, §8): natural-key clustered PK, key columns NOT NULL, no surrogate Id.
--   ModifiedAtUtc  stamped ONLY on a change Mako carries (a new version, a new validity
--                  interval, a stamped read); Mako.DLP.merge_socalgas walks it. Indexed.
--   CreatedAtUtc   set on insert, never updated.
-- Deviation (§0 P5): the version tables never delete and have no IsDeleted. Daily Operations
-- versions are immutable; the ledger uses validity intervals (ValidTo NULL = current).
-- Vendor and observation instants are Central DATETIMEOFFSET(0); audit stamps UTC DATETIME2(3).
-- =====================================================================================

IF (DB_ID(N'SoCalGas') IS NULL)
    BEGIN
        CREATE DATABASE [SoCalGas] COLLATE SQL_Latin1_General_CP1_CI_AS;
    END
GO

-- A pre-existing SoCalGas database with another collation would break the merge's name joins
-- to the Mako lookups. Stop rather than build on it.
IF (CONVERT(NVARCHAR(128), DATABASEPROPERTYEX(N'SoCalGas', 'Collation')) <> N'SQL_Latin1_General_CP1_CI_AS')
    BEGIN
        RAISERROR(N'001 refused: database SoCalGas exists with a collation other than SQL_Latin1_General_CP1_CI_AS (Mako''s). Nothing else was changed.', 16, 1);
        SET NOEXEC ON;
    END
GO

USE [SoCalGas];
GO

SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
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
-- Reference (§8.1). The Mako* columns are VARCHAR(150) in the shared collation, the lookups'
-- own type, so the merge joins them to vendor.Operations_Forecast_* without conversion.
-- =====================================================================================

-- -------------------------------------------------------------------------------------
-- arm.DailyOpsRow - the 28 Daily Operations rows (API §1.5). RowId is the label cell's td@id.
-- MakoGroup carries the legacy group with its four overrides (Capacity x2, Balancing, Storage);
-- MakoOperation is the stored vendor.Operations_Forecast_Operation name (ids 1-28), equal to
-- the label. A row with a NULL MakoOperation is stored in arm and never sent to Mako.
-- -------------------------------------------------------------------------------------
IF (OBJECT_ID(N'arm.DailyOpsRow', N'U') IS NULL)
    BEGIN
        CREATE TABLE arm.DailyOpsRow
        (
            RowId         VARCHAR(40)   NOT NULL,
            RowLabel      NVARCHAR(100) NOT NULL,
            Section       VARCHAR(20)   NOT NULL,
            GroupAttr     VARCHAR(40)   NOT NULL,     -- as published, incl. the five leading spaces
            Unit          VARCHAR(8)    NOT NULL,     -- Dth/d, Dth, MCF, degF (the page says (Dth) for all)
            IsSubtotal    BIT           NOT NULL,
            MakoGroup     VARCHAR(150)  NULL,
            MakoOperation VARCHAR(150)  NULL,
            SortOrder     TINYINT       NOT NULL,
            ModifiedAtUtc DATETIME2(3)  NOT NULL CONSTRAINT DF_DailyOpsRow_ModifiedAtUtc DEFAULT (SYSUTCDATETIME()),
            CreatedAtUtc  DATETIME2(3)  NOT NULL CONSTRAINT DF_DailyOpsRow_CreatedAtUtc DEFAULT (SYSUTCDATETIME()),
            CONSTRAINT PK_DailyOpsRow PRIMARY KEY CLUSTERED (RowId),
            CONSTRAINT UQ_DailyOpsRow_SortOrder UNIQUE (SortOrder)
        );
    END
GO

-- -------------------------------------------------------------------------------------
-- arm.MaintenancePoint - the 27 ledger points (API §2.4). PointNo = the showReductionDetailsPanel
-- argument and the maintData key. Header points (1, 25) carry no values and no Mako mapping.
-- MakoGroup = the five legacy zone groups (ids 12-16); MakoOperation = ids 71-95 (the labels).
-- -------------------------------------------------------------------------------------
IF (OBJECT_ID(N'arm.MaintenancePoint', N'U') IS NULL)
    BEGIN
        CREATE TABLE arm.MaintenancePoint
        (
            PointNo       TINYINT      NOT NULL,
            PointType     CHAR(3)      NOT NULL,
            Label         NVARCHAR(60) NOT NULL,
            IsHeader      BIT          NOT NULL,
            MakoGroup     VARCHAR(150) NULL,
            MakoOperation VARCHAR(150) NULL,
            SortOrder     TINYINT      NOT NULL,
            ModifiedAtUtc DATETIME2(3) NOT NULL CONSTRAINT DF_MaintenancePoint_ModifiedAtUtc DEFAULT (SYSUTCDATETIME()),
            CreatedAtUtc  DATETIME2(3) NOT NULL CONSTRAINT DF_MaintenancePoint_CreatedAtUtc DEFAULT (SYSUTCDATETIME()),
            CONSTRAINT PK_MaintenancePoint PRIMARY KEY CLUSTERED (PointNo)
        );
    END
GO

-- -------------------------------------------------------------------------------------
-- arm.ColumnRole - the five Daily Operations columns (td@groupType), day offset from the page
-- date E, and the Mako category name (the legacy "(Dth)" names, SC7).
-- -------------------------------------------------------------------------------------
IF (OBJECT_ID(N'arm.ColumnRole', N'U') IS NULL)
    BEGIN
        CREATE TABLE arm.ColumnRole
        (
            ColumnRole    CHAR(4)      NOT NULL,
            DayOffset     SMALLINT     NOT NULL,
            MakoCategory  VARCHAR(150) NOT NULL,
            ModifiedAtUtc DATETIME2(3) NOT NULL CONSTRAINT DF_ColumnRole_ModifiedAtUtc DEFAULT (SYSUTCDATETIME()),
            CreatedAtUtc  DATETIME2(3) NOT NULL CONSTRAINT DF_ColumnRole_CreatedAtUtc DEFAULT (SYSUTCDATETIME()),
            CONSTRAINT PK_ColumnRole PRIMARY KEY CLUSTERED (ColumnRole),
            CONSTRAINT UQ_ColumnRole_DayOffset UNIQUE (DayOffset)
        );
    END
GO

-- -------------------------------------------------------------------------------------
-- Seeds. The degree sign is written as CHAR(176) / NCHAR(176) so the file's own encoding cannot
-- change it: in this database's collation (code page 1252) that is byte 0xB0, exactly as Mako
-- stores op 1 (§13a item 6).
-- -------------------------------------------------------------------------------------
SET NOCOUNT ON;

MERGE INTO arm.DailyOpsRow AS d
USING (
    VALUES
        ('LINE85',                        N'CP - Line 85',                                          'Receipts',   'receipts',          'Dth/d', 0, 'Receipts',   'CP - Line 85',                                          1),
        ('COASTAL',                       N'CP - North Coastal',                                    'Receipts',   'receipts',          'Dth/d', 0, 'Receipts',   'CP - North Coastal',                                    2),
        ('CPNORTH',                       N'CP - North Desert',                                     'Receipts',   'receipts',          'Dth/d', 0, 'Receipts',   'CP - North Desert',                                     3),
        ('OTHERS',                        N'CP - Others',                                           'Receipts',   'receipts',          'Dth/d', 0, 'Receipts',   'CP - Others',                                           4),
        ('CPSOUTH',                       N'CP - South Desert',                                     'Receipts',   'receipts',          'Dth/d', 0, 'Receipts',   'CP - South Desert',                                     5),
        ('CPWR',                          N'CP - Wheeler Ridge',                                    'Receipts',   'receipts',          'Dth/d', 0, 'Receipts',   'CP - Wheeler Ridge',                                    6),
        ('S_EPEHR',                       N'El Paso - Ehrenberg',                                   'Receipts',   'receipts',          'Dth/d', 0, 'Receipts',   'El Paso - Ehrenberg',                                   7),
        ('S_EPTOP',                       N'El Paso - Topock',                                      'Receipts',   'receipts',          'Dth/d', 0, 'Receipts',   'El Paso - Topock',                                      8),
        ('S_OXYR',                        N'Elk Hills - Wheeler Ridge',                             'Receipts',   'receipts',          'Dth/d', 0, 'Receipts',   'Elk Hills - Wheeler Ridge',                             9),
        ('S_KMKJ',                        N'Kern River/Mojave - Kramer Junction',                   'Receipts',   'receipts',          'Dth/d', 0, 'Receipts',   'Kern River/Mojave - Kramer Junction',                   10),
        ('S_KMWR',                        N'Kern River/Mojave - Wheeler Ridge',                     'Receipts',   'receipts',          'Dth/d', 0, 'Receipts',   'Kern River/Mojave - Wheeler Ridge',                     11),
        ('S_NBPBLY',                      N'North Baja - Blythe',                                   'Receipts',   'receipts',          'Dth/d', 0, 'Receipts',   'North Baja - Blythe',                                   12),
        ('S_pge',                         N'PG & E - Wheeler Ridge',                                'Receipts',   'receipts',          'Dth/d', 0, 'Receipts',   'PG & E - Wheeler Ridge',                                13),
        ('S_TGNOTAY',                     N'TGN - Otay Mesa',                                       'Receipts',   'receipts',          'Dth/d', 0, 'Receipts',   'TGN - Otay Mesa',                                       14),
        ('S_TWNND',                       N'Transwestern - North Needles',                          'Receipts',   'receipts',          'Dth/d', 0, 'Receipts',   'Transwestern - North Needles',                          15),
        ('S_TWTOP',                       N'Transwestern - Topock',                                 'Receipts',   'receipts',          'Dth/d', 0, 'Receipts',   'Transwestern - Topock',                                 16),
        ('TOT_RECPTS',                    N'Total Receipts',                                        'Receipts',   'receipts',          'Dth/d', 1, 'Receipts',   'Total Receipts',                                        17),
        ('tsso',                          N'System Sendout',                                        'Deliveries', 'deliveries',        'Dth/d', 0, 'Deliveries', 'System Sendout',                                        18),
        ('total_deliveries',              N'Total Deliveries',                                      'Deliveries', 'deliveries',        'Dth/d', 1, 'Deliveries', 'Total Deliveries',                                      19),
        ('Tot_inj_wd',                    N'Net Injections(Withdrawals)',                           'Deliveries', 'netinjections',     'Dth/d', 0, 'Balancing',  'Net Injections(Withdrawals)',                           20),
        ('max_nc',                        N'Injection Capacity',                                    'Deliveries', 'injectionCapacity', 'Dth/d', 0, 'Capacity',   'Injection Capacity',                                    21),
        ('max_wc',                        N'Withdrawal Capacity',                                   'Deliveries', 'injectionCapacity', 'Dth/d', 0, 'Capacity',   'Withdrawal Capacity',                                   22),
        ('UGS_INV',                       N'Ending Storage Balance (MCF)',                          'Deliveries', 'storage_activity',  'MCF',   1, 'Storage',    'Ending Storage Balance (MCF)',                          23),
        ('customer_imbalance',            N'Total Daily Customer Imbalance',                        'Balancing',  '     Balancing',    'Dth/d', 0, 'Balancing',  'Total Daily Customer Imbalance',                        24),
        ('cumulative_customer_imbalance', N'Cumulative Customer Imbalance',                         'Balancing',  '     Balancing',    'Dth',   0, 'Balancing',  'Cumulative Customer Imbalance',                         25),
        ('strg_wdr_bal',                  N'Storage Injection for Customer Balancing(Withdrawal)',  'Balancing',  '     Balancing',    'Dth/d', 0, 'Balancing',  'Storage Injection for Customer Balancing(Withdrawal)',  26),
        ('txn_fuel_use',                  N'Transmission Fuel Use',                                 'Balancing',  'txnFuelUse',        'Dth/d', 0, 'Balancing',  'Transmission Fuel Use',                                 27),
        ('cwa_temp',                      N'Composite Weighted Average Temperature (' + NCHAR(176) + N' F)',
                                                                                                    'Balancing',  'compWgtAvTemp',     'degF',  0, 'Balancing',
                                          'Composite Weighted Average Temperature (' + CHAR(176) + ' F)',                                                             28)
) AS s (RowId, RowLabel, Section, GroupAttr, Unit, IsSubtotal, MakoGroup, MakoOperation, SortOrder)
    ON d.RowId = s.RowId
WHEN MATCHED AND EXISTS (
        SELECT s.RowLabel COLLATE Latin1_General_BIN2, s.Section COLLATE Latin1_General_BIN2, s.GroupAttr COLLATE Latin1_General_BIN2,
               s.Unit COLLATE Latin1_General_BIN2, CAST(s.IsSubtotal AS BIT), s.MakoGroup COLLATE Latin1_General_BIN2,
               s.MakoOperation COLLATE Latin1_General_BIN2, CAST(s.SortOrder AS TINYINT)
        EXCEPT
        SELECT d.RowLabel, d.Section, d.GroupAttr, d.Unit, d.IsSubtotal, d.MakoGroup, d.MakoOperation, d.SortOrder
    ) THEN
    UPDATE SET
        d.RowLabel = s.RowLabel,
        d.Section = s.Section,
        d.GroupAttr = s.GroupAttr,
        d.Unit = s.Unit,
        d.IsSubtotal = s.IsSubtotal,
        d.MakoGroup = s.MakoGroup,
        d.MakoOperation = s.MakoOperation,
        d.SortOrder = s.SortOrder,
        d.ModifiedAtUtc = SYSUTCDATETIME()
WHEN NOT MATCHED BY TARGET THEN
    INSERT (RowId, RowLabel, Section, GroupAttr, Unit, IsSubtotal, MakoGroup, MakoOperation, SortOrder)
    VALUES (s.RowId, s.RowLabel, s.Section, s.GroupAttr, s.Unit, s.IsSubtotal, s.MakoGroup, s.MakoOperation, s.SortOrder);
GO

MERGE INTO arm.MaintenancePoint AS d
USING (
    VALUES
        ( 1, '001', N'Total L.85, N.Coastal, & Other CA Production', 1, NULL,                                            NULL,                         1),
        ( 2, '002', N'CP-Line 85',                                   0, 'Total L.85, N.Coastal, & Other CA Production', 'CP-Line 85',                 2),
        ( 3, '003', N'CP-North Coastal',                             0, 'Total L.85, N.Coastal, & Other CA Production', 'CP-North Coastal',           3),
        ( 4, '004', N'CP-Other',                                     0, 'Total L.85, N.Coastal, & Other CA Production', 'CP-Other',                   4),
        ( 5, '005', N'Southern Zone',                                0, 'Southern Zone',                                'Southern Zone',              5),
        ( 6, '006', N'Blythe Sub Zone',                              0, 'Southern Zone',                                'Blythe Sub Zone',            6),
        ( 7, '007', N'EP-Ehrenberg',                                 0, 'Southern Zone',                                'EP-Ehrenberg',               7),
        ( 8, '008', N'NBP-Blythe',                                   0, 'Southern Zone',                                'NBP-Blythe',                 8),
        ( 9, '009', N'TGN-Otay Mesa',                                0, 'Southern Zone',                                'TGN-Otay Mesa',              9),
        (10, '010', N'CP-South Desert',                              0, 'Southern Zone',                                'CP-South Desert',            10),
        (11, '011', N'Northern Zone',                                0, 'Northern Zone',                                'Northern Zone',              11),
        (12, '012', N'Needles/Topock - Area Zone',                   0, 'Northern Zone',                                'Needles/Topock - Area Zone', 12),
        (13, '013', N'Topock Sub Zone',                              0, 'Northern Zone',                                'Topock Sub Zone',            13),
        (14, '014', N'EP-Topock',                                    0, 'Northern Zone',                                'EP-Topock',                  14),
        (15, '015', N'TW-Topock',                                    0, 'Northern Zone',                                'TW-Topock',                  15),
        (16, '016', N'TW-Needles',                                   0, 'Northern Zone',                                'TW-Needles',                 16),
        (17, '017', N'KR/MP - Kramer Junction',                      0, 'Northern Zone',                                'KR/MP - Kramer Junction',    17),
        (18, '018', N'CP-North Desert',                              0, 'Northern Zone',                                'CP-North Desert',            18),
        (19, '019', N'Wheeler Ridge Zone',                           0, 'Wheeler Ridge Zone',                           'Wheeler Ridge Zone',         19),
        (20, '020', N'KR/MP - Wheeler Ridge',                        0, 'Wheeler Ridge Zone',                           'KR/MP - Wheeler Ridge',      20),
        (21, '021', N'North - Wheeler Ridge',                        0, 'Wheeler Ridge Zone',                           'North - Wheeler Ridge',      21),
        (22, '022', N'PGE-Wheeler Ridge',                            0, 'Wheeler Ridge Zone',                           'PGE-Wheeler Ridge',          22),
        (23, '023', N'EH-Wheeler Ridge',                             0, 'Wheeler Ridge Zone',                           'EH-Wheeler Ridge',           23),
        (24, '024', N'CP-Wheeler Ridge',                             0, 'Wheeler Ridge Zone',                           'CP-Wheeler Ridge',           24),
        (25, '025', N'Storage',                                      1, NULL,                                            NULL,                         25),
        (26, '026', N'Storage - INJ',                                0, 'Storage',                                      'Storage - INJ',              26),
        (27, '027', N'Storage - WTH',                                0, 'Storage',                                      'Storage - WTH',              27)
) AS s (PointNo, PointType, Label, IsHeader, MakoGroup, MakoOperation, SortOrder)
    ON d.PointNo = s.PointNo
WHEN MATCHED AND EXISTS (
        SELECT s.PointType COLLATE Latin1_General_BIN2, s.Label COLLATE Latin1_General_BIN2, CAST(s.IsHeader AS BIT),
               CAST(s.MakoGroup AS VARCHAR(150)) COLLATE Latin1_General_BIN2, CAST(s.MakoOperation AS VARCHAR(150)) COLLATE Latin1_General_BIN2,
               CAST(s.SortOrder AS TINYINT)
        EXCEPT
        SELECT d.PointType, d.Label, d.IsHeader, d.MakoGroup, d.MakoOperation, d.SortOrder
    ) THEN
    UPDATE SET
        d.PointType = s.PointType,
        d.Label = s.Label,
        d.IsHeader = s.IsHeader,
        d.MakoGroup = s.MakoGroup,
        d.MakoOperation = s.MakoOperation,
        d.SortOrder = s.SortOrder,
        d.ModifiedAtUtc = SYSUTCDATETIME()
WHEN NOT MATCHED BY TARGET THEN
    INSERT (PointNo, PointType, Label, IsHeader, MakoGroup, MakoOperation, SortOrder)
    VALUES (s.PointNo, s.PointType, s.Label, s.IsHeader, s.MakoGroup, s.MakoOperation, s.SortOrder);
GO

MERGE INTO arm.ColumnRole AS d
USING (
    VALUES
        ('daf',  -1, 'Actual (Dth)'),
        ('dof',   0, 'Estimate (Dth)'),
        ('dbf',   1, 'Forecast (Dth)'),
        ('dbf1',  2, 'Forecast (Dth)'),
        ('dbf2',  3, 'Forecast (Dth)')
) AS s (ColumnRole, DayOffset, MakoCategory)
    ON d.ColumnRole = s.ColumnRole
WHEN MATCHED AND (d.DayOffset <> s.DayOffset OR d.MakoCategory COLLATE Latin1_General_BIN2 <> s.MakoCategory) THEN
    UPDATE SET
        d.DayOffset = s.DayOffset,
        d.MakoCategory = s.MakoCategory,
        d.ModifiedAtUtc = SYSUTCDATETIME()
WHEN NOT MATCHED BY TARGET THEN
    INSERT (ColumnRole, DayOffset, MakoCategory)
    VALUES (s.ColumnRole, s.DayOffset, s.MakoCategory);
GO

-- =====================================================================================
-- Daily Operations (§8.2)
-- =====================================================================================

-- -------------------------------------------------------------------------------------
-- arm.DailyOpsVersion - one row per DISTINCT version of page E (S2): a new row only when the
-- 140-cell content hash differs from E's latest version, so A -> B -> A is three versions.
-- FirstSeenBy: L live poll, C correction pass, F fill / settled. LastSeenAt / SeenCount move on
-- every identical re-read WITHOUT stamping ModifiedAtUtc (nothing Mako carries changed).
-- -------------------------------------------------------------------------------------
IF (OBJECT_ID(N'arm.DailyOpsVersion', N'U') IS NULL)
    BEGIN
        CREATE TABLE arm.DailyOpsVersion
        (
            EstimateDate    DATE              NOT NULL,
            VersionSeq      SMALLINT          NOT NULL,
            ContentHash     BINARY(32)        NOT NULL,
            FirstSeenAt     DATETIMEOFFSET(0) NOT NULL,     -- Central; the Mako VintageAt
            LastSeenAt      DATETIMEOFFSET(0) NOT NULL,
            SeenCount       INT               NOT NULL,
            FirstSeenBy     CHAR(1)           NOT NULL,
            LastUpdatedText VARCHAR(40)       NULL,         -- 'MM/dd/yyyy hh:mm AM PCT' as published
            LastUpdatedAt   DATETIMEOFFSET(0) NULL,         -- that stamp, Pacific rule -> Central
            ModifiedAtUtc   DATETIME2(3)      NOT NULL CONSTRAINT DF_DailyOpsVersion_ModifiedAtUtc DEFAULT (SYSUTCDATETIME()),
            CreatedAtUtc    DATETIME2(3)      NOT NULL CONSTRAINT DF_DailyOpsVersion_CreatedAtUtc DEFAULT (SYSUTCDATETIME()),
            CONSTRAINT PK_DailyOpsVersion PRIMARY KEY CLUSTERED (EstimateDate, VersionSeq),
            CONSTRAINT CK_DailyOpsVersion_FirstSeenBy CHECK (FirstSeenBy IN ('L', 'C', 'F')),
            CONSTRAINT CK_DailyOpsVersion_VersionSeq CHECK (VersionSeq >= 1)
        );
    END
GO

IF (NOT EXISTS (
        SELECT 1
            FROM sys.indexes
            WHERE object_id = OBJECT_ID(N'arm.DailyOpsVersion')
              AND name = N'IX_DailyOpsVersion_FirstSeenAt'
    ))
    BEGIN
        CREATE NONCLUSTERED INDEX IX_DailyOpsVersion_FirstSeenAt
            ON arm.DailyOpsVersion (FirstSeenAt);
    END
GO

IF (NOT EXISTS (
        SELECT 1
            FROM sys.indexes
            WHERE object_id = OBJECT_ID(N'arm.DailyOpsVersion')
              AND name = N'IX_DailyOpsVersion_ModifiedAtUtc'
    ))
    BEGIN
        CREATE NONCLUSTERED INDEX IX_DailyOpsVersion_ModifiedAtUtc
            ON arm.DailyOpsVersion (ModifiedAtUtc);
    END
GO

-- -------------------------------------------------------------------------------------
-- arm.DailyOpsValue - 140 rows per version (28 rows x 5 roles; more only if the vendor adds a
-- row). Value = td@realValue; measured values are integers (scale 0 + 3 headroom). NULL = the
-- structurally blank cells (14 a page). RowId is not constrained to the seed: an unknown vendor
-- row is stored and simply not mapped to Mako.
-- -------------------------------------------------------------------------------------
IF (OBJECT_ID(N'arm.DailyOpsValue', N'U') IS NULL)
    BEGIN
        CREATE TABLE arm.DailyOpsValue
        (
            EstimateDate  DATE          NOT NULL,
            VersionSeq    SMALLINT      NOT NULL,
            RowId         VARCHAR(40)   NOT NULL,
            ColumnRole    CHAR(4)       NOT NULL,
            ColumnDate    DATE          NOT NULL,
            Value         DECIMAL(19,3) NULL,
            DisplayText   NVARCHAR(32)  NULL,
            ModifiedAtUtc DATETIME2(3)  NOT NULL CONSTRAINT DF_DailyOpsValue_ModifiedAtUtc DEFAULT (SYSUTCDATETIME()),
            CreatedAtUtc  DATETIME2(3)  NOT NULL CONSTRAINT DF_DailyOpsValue_CreatedAtUtc DEFAULT (SYSUTCDATETIME()),
            CONSTRAINT PK_DailyOpsValue PRIMARY KEY CLUSTERED (EstimateDate, VersionSeq, RowId, ColumnRole),
            CONSTRAINT FK_DailyOpsValue_DailyOpsVersion FOREIGN KEY (EstimateDate, VersionSeq)
                REFERENCES arm.DailyOpsVersion (EstimateDate, VersionSeq)
        )
        WITH (DATA_COMPRESSION = PAGE);
    END
GO

IF (NOT EXISTS (
        SELECT 1
            FROM sys.indexes
            WHERE object_id = OBJECT_ID(N'arm.DailyOpsValue')
              AND name = N'IX_DailyOpsValue_ModifiedAtUtc'
    ))
    BEGIN
        CREATE NONCLUSTERED INDEX IX_DailyOpsValue_ModifiedAtUtc
            ON arm.DailyOpsValue (ModifiedAtUtc)
            WITH (DATA_COMPRESSION = PAGE);
    END
GO

-- =====================================================================================
-- Maintenance ledger (§8.3). Validity intervals: ValidTo NULL = the current version. A read
-- closes a changed version (ValidTo = the read instant) and opens a new one; an unchanged value
-- writes nothing. Rows outside a read's [From, To] are never touched.
-- =====================================================================================

-- -------------------------------------------------------------------------------------
-- arm.LedgerCapacity - per (FlowDate, PointNo): firm capacity (script only, S3), available
-- capacity and the total reduction, as published (reductions positive). IsClamped marks the
-- published Available-0 clamp: Sum(reductions) > firm, valid data (§7.3, §13a item 12).
-- -------------------------------------------------------------------------------------
IF (OBJECT_ID(N'arm.LedgerCapacity', N'U') IS NULL)
    BEGIN
        CREATE TABLE arm.LedgerCapacity
        (
            FlowDate              DATE              NOT NULL,
            PointNo               TINYINT           NOT NULL,
            ValidFrom             DATETIMEOFFSET(0) NOT NULL,   -- Central read instant
            ValidTo               DATETIMEOFFSET(0) NULL,       -- NULL = current
            FirmCapacity          DECIMAL(19,3)     NULL,
            AvailableFirmCapacity DECIMAL(19,3)     NULL,
            CapacityReduction     DECIMAL(19,3)     NULL,
            EventCount            TINYINT           NOT NULL,
            IsClamped             AS CONVERT(BIT, CASE WHEN CapacityReduction > FirmCapacity THEN 1 ELSE 0 END) PERSISTED,
            ModifiedAtUtc         DATETIME2(3)      NOT NULL CONSTRAINT DF_LedgerCapacity_ModifiedAtUtc DEFAULT (SYSUTCDATETIME()),
            CreatedAtUtc          DATETIME2(3)      NOT NULL CONSTRAINT DF_LedgerCapacity_CreatedAtUtc DEFAULT (SYSUTCDATETIME()),
            CONSTRAINT PK_LedgerCapacity PRIMARY KEY CLUSTERED (FlowDate, PointNo, ValidFrom),
            CONSTRAINT CK_LedgerCapacity_Interval CHECK (ValidTo IS NULL OR ValidTo > ValidFrom)
        )
        WITH (DATA_COMPRESSION = PAGE);
    END
GO

IF (NOT EXISTS (
        SELECT 1
            FROM sys.indexes
            WHERE object_id = OBJECT_ID(N'arm.LedgerCapacity')
              AND name = N'UX_LedgerCapacity_Current'
    ))
    BEGIN
        CREATE UNIQUE NONCLUSTERED INDEX UX_LedgerCapacity_Current
            ON arm.LedgerCapacity (FlowDate, PointNo)
            INCLUDE (ValidFrom, FirmCapacity, AvailableFirmCapacity, CapacityReduction, EventCount)
            WHERE ValidTo IS NULL;
    END
GO

IF (NOT EXISTS (
        SELECT 1
            FROM sys.indexes
            WHERE object_id = OBJECT_ID(N'arm.LedgerCapacity')
              AND name = N'IX_LedgerCapacity_ModifiedAtUtc'
    ))
    BEGIN
        CREATE NONCLUSTERED INDEX IX_LedgerCapacity_ModifiedAtUtc
            ON arm.LedgerCapacity (ModifiedAtUtc);
    END
GO

-- -------------------------------------------------------------------------------------
-- arm.LedgerEvent - per-event detail (S3): one validity interval per (FlowDate, PointNo, EventId).
-- -------------------------------------------------------------------------------------
IF (OBJECT_ID(N'arm.LedgerEvent', N'U') IS NULL)
    BEGIN
        CREATE TABLE arm.LedgerEvent
        (
            FlowDate      DATE              NOT NULL,
            PointNo       TINYINT           NOT NULL,
            EventId       VARCHAR(10)       NOT NULL,
            ValidFrom     DATETIMEOFFSET(0) NOT NULL,
            ValidTo       DATETIMEOFFSET(0) NULL,
            Reduction     DECIMAL(19,3)     NOT NULL,   -- positive, as published
            Description   NVARCHAR(2000)    NULL,       -- tabs, \n and trailing spaces kept
            ModifiedAtUtc DATETIME2(3)      NOT NULL CONSTRAINT DF_LedgerEvent_ModifiedAtUtc DEFAULT (SYSUTCDATETIME()),
            CreatedAtUtc  DATETIME2(3)      NOT NULL CONSTRAINT DF_LedgerEvent_CreatedAtUtc DEFAULT (SYSUTCDATETIME()),
            CONSTRAINT PK_LedgerEvent PRIMARY KEY CLUSTERED (FlowDate, PointNo, EventId, ValidFrom),
            CONSTRAINT CK_LedgerEvent_Interval CHECK (ValidTo IS NULL OR ValidTo > ValidFrom)
        )
        WITH (DATA_COMPRESSION = PAGE);
    END
GO

IF (NOT EXISTS (
        SELECT 1
            FROM sys.indexes
            WHERE object_id = OBJECT_ID(N'arm.LedgerEvent')
              AND name = N'UX_LedgerEvent_Current'
    ))
    BEGIN
        CREATE UNIQUE NONCLUSTERED INDEX UX_LedgerEvent_Current
            ON arm.LedgerEvent (FlowDate, PointNo, EventId)
            WHERE ValidTo IS NULL;
    END
GO

IF (NOT EXISTS (
        SELECT 1
            FROM sys.indexes
            WHERE object_id = OBJECT_ID(N'arm.LedgerEvent')
              AND name = N'IX_LedgerEvent_ModifiedAtUtc'
    ))
    BEGIN
        CREATE NONCLUSTERED INDEX IX_LedgerEvent_ModifiedAtUtc
            ON arm.LedgerEvent (ModifiedAtUtc);
    END
GO

-- -------------------------------------------------------------------------------------
-- arm.LedgerRead - one row per applied ledger read: the vintage anchor for Mako source 5 (§9.8).
-- ReportDay = the Pacific date of ReadAt. ReadKind: W window, P probe, H past hot, S settled /
-- fill, A audit. ModifiedAtUtc is the merge's stamp and is set ONLY when the read changed a
-- capacity or event row, or is the first W read of its report day; NULL = an unstamped read
-- (deviation from the P5 NOT NULL: "not stamped" must be representable).
-- -------------------------------------------------------------------------------------
IF (OBJECT_ID(N'arm.LedgerRead', N'U') IS NULL)
    BEGIN
        CREATE TABLE arm.LedgerRead
        (
            ReadAt            DATETIMEOFFSET(0) NOT NULL,
            ReadKind          CHAR(1)           NOT NULL,
            ReportDay         DATE              NOT NULL,
            FromDate          DATE              NOT NULL,
            ToDate            DATE              NOT NULL,
            LastPublishedText VARCHAR(40)       NULL,
            LastPublishedAt   DATETIMEOFFSET(0) NULL,
            CellsChanged      INT               NOT NULL,
            EventsChanged     INT               NOT NULL,
            RunId             UNIQUEIDENTIFIER  NULL,
            LoadToken         UNIQUEIDENTIFIER  NOT NULL,
            ModifiedAtUtc     DATETIME2(3)      NULL,
            CreatedAtUtc      DATETIME2(3)      NOT NULL CONSTRAINT DF_LedgerRead_CreatedAtUtc DEFAULT (SYSUTCDATETIME()),
            CONSTRAINT PK_LedgerRead PRIMARY KEY CLUSTERED (ReadAt),
            CONSTRAINT CK_LedgerRead_ReadKind CHECK (ReadKind IN ('W', 'P', 'H', 'S', 'A')),
            CONSTRAINT CK_LedgerRead_Range CHECK (ToDate >= FromDate)
        );
    END
GO

IF (NOT EXISTS (
        SELECT 1
            FROM sys.indexes
            WHERE object_id = OBJECT_ID(N'arm.LedgerRead')
              AND name = N'IX_LedgerRead_ReportDay'
    ))
    BEGIN
        CREATE NONCLUSTERED INDEX IX_LedgerRead_ReportDay
            ON arm.LedgerRead (ReportDay, ReadAt)
            INCLUDE (ReadKind, ModifiedAtUtc);
    END
GO

IF (NOT EXISTS (
        SELECT 1
            FROM sys.indexes
            WHERE object_id = OBJECT_ID(N'arm.LedgerRead')
              AND name = N'IX_LedgerRead_ModifiedAtUtc'
    ))
    BEGIN
        CREATE NONCLUSTERED INDEX IX_LedgerRead_ModifiedAtUtc
            ON arm.LedgerRead (ModifiedAtUtc)
            INCLUDE (ReportDay);
    END
GO

-- =====================================================================================
-- Stage tables (P1): LoadToken + the TVP columns of 002, in the same order, + StagedAt. The PK
-- repeats the natural key under the token, so a duplicate key fails the stage call.
-- =====================================================================================
IF (OBJECT_ID(N'arm.DailyOpsValue_Stage', N'U') IS NULL)
    BEGIN
        CREATE TABLE arm.DailyOpsValue_Stage
        (
            LoadToken    UNIQUEIDENTIFIER NOT NULL,
            EstimateDate DATE             NOT NULL,
            RowId        VARCHAR(40)      NOT NULL,
            ColumnRole   CHAR(4)          NOT NULL,
            ColumnDate   DATE             NOT NULL,
            Value        DECIMAL(19,3)    NULL,
            DisplayText  NVARCHAR(32)     NULL,
            StagedAt     DATETIME2(3)     NOT NULL CONSTRAINT DF_DailyOpsValue_Stage_StagedAt DEFAULT (SYSUTCDATETIME()),
            CONSTRAINT PK_DailyOpsValue_Stage PRIMARY KEY CLUSTERED (LoadToken, EstimateDate, RowId, ColumnRole)
        );
    END
GO

IF (NOT EXISTS (
        SELECT 1
            FROM sys.indexes
            WHERE object_id = OBJECT_ID(N'arm.DailyOpsValue_Stage')
              AND name = N'IX_DailyOpsValue_Stage_StagedAt'
    ))
    BEGIN
        CREATE NONCLUSTERED INDEX IX_DailyOpsValue_Stage_StagedAt
            ON arm.DailyOpsValue_Stage (StagedAt);
    END
GO

IF (OBJECT_ID(N'arm.LedgerCell_Stage', N'U') IS NULL)
    BEGIN
        CREATE TABLE arm.LedgerCell_Stage
        (
            LoadToken             UNIQUEIDENTIFIER NOT NULL,
            Kind                  CHAR(1)          NOT NULL,   -- C capacity, E event
            FlowDate              DATE             NOT NULL,
            PointNo               TINYINT          NOT NULL,
            EventId               VARCHAR(10)      NOT NULL,   -- '' for C
            FirmCapacity          DECIMAL(19,3)    NULL,
            AvailableFirmCapacity DECIMAL(19,3)    NULL,
            CapacityReduction     DECIMAL(19,3)    NULL,
            EventReduction        DECIMAL(19,3)    NULL,
            Description           NVARCHAR(2000)   NULL,
            StagedAt              DATETIME2(3)     NOT NULL CONSTRAINT DF_LedgerCell_Stage_StagedAt DEFAULT (SYSUTCDATETIME()),
            CONSTRAINT PK_LedgerCell_Stage PRIMARY KEY CLUSTERED (LoadToken, Kind, FlowDate, PointNo, EventId)
        );
    END
GO

IF (NOT EXISTS (
        SELECT 1
            FROM sys.indexes
            WHERE object_id = OBJECT_ID(N'arm.LedgerCell_Stage')
              AND name = N'IX_LedgerCell_Stage_StagedAt'
    ))
    BEGIN
        CREATE NONCLUSTERED INDEX IX_LedgerCell_Stage_StagedAt
            ON arm.LedgerCell_Stage (StagedAt);
    END
GO

-- -------------------------------------------------------------------------------------
-- arm.StageHold - one row per guard trip (51603). The apply rolls back, records the trip here,
-- then raises 51603; the loader keeps that token's stage rows for diagnosis. Here the guard is
-- the ledger's empty-event guard (§7.4 step 3).
-- -------------------------------------------------------------------------------------
IF (OBJECT_ID(N'arm.StageHold', N'U') IS NULL)
    BEGIN
        CREATE TABLE arm.StageHold
        (
            LoadToken         UNIQUEIDENTIFIER NOT NULL,
            TableName         SYSNAME          NOT NULL,
            Scope             NVARCHAR(400)    NOT NULL,
            LiveRows          INT              NOT NULL,   -- open events in the range
            StagedRows        INT              NOT NULL,   -- events the read returned
            DeleteRows        INT              NOT NULL,   -- open events the read would close
            MaxDeleteFraction DECIMAL(9,6)     NOT NULL,
            HeldAtUtc         DATETIME2(3)     NOT NULL CONSTRAINT DF_StageHold_HeldAtUtc DEFAULT (SYSUTCDATETIME()),
            CONSTRAINT PK_StageHold PRIMARY KEY CLUSTERED (LoadToken)
        );
    END
GO

-- -------------------------------------------------------------------------------------
-- arm.VendorFloor - one row: the Daily Operations archive floor parsed from the msg:24526 text
-- (§5.3). No row (or a failed probe) means no fill units.
-- -------------------------------------------------------------------------------------
IF (OBJECT_ID(N'arm.VendorFloor', N'U') IS NULL)
    BEGIN
        CREATE TABLE arm.VendorFloor
        (
            Id            TINYINT           NOT NULL CONSTRAINT DF_VendorFloor_Id DEFAULT (1),
            FloorDate     DATE              NOT NULL,
            ProbedAt      DATETIMEOFFSET(0) NOT NULL,   -- Central
            ModifiedAtUtc DATETIME2(3)      NOT NULL CONSTRAINT DF_VendorFloor_ModifiedAtUtc DEFAULT (SYSUTCDATETIME()),
            CreatedAtUtc  DATETIME2(3)      NOT NULL CONSTRAINT DF_VendorFloor_CreatedAtUtc DEFAULT (SYSUTCDATETIME()),
            CONSTRAINT PK_VendorFloor PRIMARY KEY CLUSTERED (Id),
            CONSTRAINT CK_VendorFloor_Id CHECK (Id = 1)
        );
    END
GO

SET NOEXEC OFF;
GO
