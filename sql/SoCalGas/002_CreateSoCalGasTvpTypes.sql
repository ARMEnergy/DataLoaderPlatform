USE [SoCalGas];
GO

-- =====================================================================================
-- SoCalGas 002 - table-valued parameter types (the stage contract)
--
-- WHERE IT RUNS    ARMH-OPSDB01 (DEV first) / database SoCalGas.
-- WHAT IT CHANGES  Creates arm.DailyOpsValue_Type and arm.LedgerCell_Type.
-- ORDER (§10)      Step 2, after 001 and before 003 (the stage procs take these types).
-- RE-RUNNABLE      Creation-guarded: re-running never alters an existing type. To change a
--                  type, drop the procs that use it (003), drop and recreate the type, then
--                  re-run 003 - and change the C# row builder in the same release.
-- REVERT           999_DropSoCalGasObjects.sql.
--
-- ⚠ CONTRACT (design §8.2, §8.3). A TVP binds BY POSITION: the C# StagedScopeTable.Columns must
-- match NAME + ORDER + TYPE exactly. Neither type carries LoadToken, StagedAt, VersionSeq,
-- ValidFrom/ValidTo or any stamp: the token is a proc parameter, the version and the interval
-- are decided by the apply, and the stamps are set by SQL. Key columns are NOT NULL.
--
--   arm.DailyOpsValue_Type  (EstimateDate, RowId, ColumnRole, ColumnDate, Value, DisplayText)
--   arm.LedgerCell_Type     (Kind, FlowDate, PointNo, EventId, FirmCapacity,
--                            AvailableFirmCapacity, CapacityReduction, EventReduction, Description)
--                           Kind 'C' = one capacity cell (EventId '', EventReduction and
--                           Description NULL); Kind 'E' = one event (the three capacity columns
--                           NULL). One TVP, so a ledger read applies in ONE transaction.
-- =====================================================================================

-- Daily Operations: 140 rows a page (28 rows x 5 column roles)
IF (TYPE_ID(N'arm.DailyOpsValue_Type') IS NULL)
    BEGIN
        CREATE TYPE arm.DailyOpsValue_Type AS TABLE
        (
            EstimateDate DATE          NOT NULL,
            RowId        VARCHAR(40)   NOT NULL,
            ColumnRole   CHAR(4)       NOT NULL,
            ColumnDate   DATE          NOT NULL,
            Value        DECIMAL(19,3) NULL,
            DisplayText  NVARCHAR(32)  NULL
        );
    END
GO

-- Maintenance ledger: capacity cells and events of one read range
IF (TYPE_ID(N'arm.LedgerCell_Type') IS NULL)
    BEGIN
        CREATE TYPE arm.LedgerCell_Type AS TABLE
        (
            Kind                  CHAR(1)        NOT NULL,
            FlowDate              DATE           NOT NULL,
            PointNo               TINYINT        NOT NULL,
            EventId               VARCHAR(10)    NOT NULL,
            FirmCapacity          DECIMAL(19,3)  NULL,
            AvailableFirmCapacity DECIMAL(19,3)  NULL,
            CapacityReduction     DECIMAL(19,3)  NULL,
            EventReduction        DECIMAL(19,3)  NULL,
            Description           NVARCHAR(2000) NULL
        );
    END
GO
