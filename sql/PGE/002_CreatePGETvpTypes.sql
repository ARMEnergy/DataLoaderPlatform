USE [PGE];
GO

-- =====================================================================================
-- PGE 002 - table-valued parameter types (the stage contract)
--
-- WHERE IT RUNS    ARMH-OPSDB01 (DEV first) / database PGE.
-- WHAT IT CHANGES  Creates arm.ActualValue_Type and arm.ForecastValue_Type.
-- ORDER (§10)      Step 2, after 001 and before 003 (the stage procs take these types).
-- RE-RUNNABLE      Creation-guarded: re-running never alters an existing type. To change a type,
--                  drop the procs that use it (003), drop and recreate the type, then re-run 003 -
--                  and change the C# row builder in the same release.
-- REVERT           999_DropPGEObjects.sql.
--
-- ⚠ CONTRACT (design §8.2). A TVP binds BY POSITION: the C# StagedScopeTable.Columns must match
-- NAME + ORDER + TYPE exactly. Neither type carries LoadToken, StagedAt, VersionSeq, IsDeleted or
-- any stamp: the token is a proc parameter, the version is decided by the apply, and the stamps
-- are set by SQL. Key columns are NOT NULL; Value is NULL only for the N/A token.
--
--   arm.ActualValue_Type    (Endpoint, GasDay, RowOrdinal, Value, RawToken, IsPlaceholder)
--   arm.ForecastValue_Type  (Endpoint, IssueDate, GasDay, RowOrdinal, Value, RawToken, IsPlaceholder)
-- =====================================================================================

-- Actuals: one endpoint x gas-day range (16 or 31 rows a day)
IF (TYPE_ID(N'arm.ActualValue_Type') IS NULL)
    BEGIN
        CREATE TYPE arm.ActualValue_Type AS TABLE
        (
            Endpoint      VARCHAR(12)   NOT NULL,
            GasDay        DATE          NOT NULL,
            RowOrdinal    TINYINT       NOT NULL,
            Value         DECIMAL(19,4) NULL,
            RawToken      VARCHAR(16)   NOT NULL,
            IsPlaceholder BIT           NOT NULL
        );
    END
GO

-- Forecasts: one endpoint x issue day (4 gas days x 16 or 31 rows)
IF (TYPE_ID(N'arm.ForecastValue_Type') IS NULL)
    BEGIN
        CREATE TYPE arm.ForecastValue_Type AS TABLE
        (
            Endpoint      VARCHAR(12)   NOT NULL,
            IssueDate     DATE          NOT NULL,
            GasDay        DATE          NOT NULL,
            RowOrdinal    TINYINT       NOT NULL,
            Value         DECIMAL(19,4) NULL,
            RawToken      VARCHAR(16)   NOT NULL,
            IsPlaceholder BIT           NOT NULL
        );
    END
GO
