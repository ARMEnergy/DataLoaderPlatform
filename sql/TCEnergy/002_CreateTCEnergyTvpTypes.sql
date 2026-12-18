USE [TCEnergy];
GO

-- =====================================================================================
-- TCEnergy 002 - table-valued parameter types (the stage contract)
--
-- WHERE IT RUNS    ARMH-OPSDB01 (DEV first) / database TCEnergy.
-- WHAT IT CHANGES  Creates arm.GdsrValue_Type, arm.DopValue_Type and arm.ChartDay_Type.
-- ORDER (§10)      Step 2, after 001 and before 003 (the stage procs take these types).
-- RE-RUNNABLE      Creation-guarded: re-running never alters an existing type. To change a
--                  type, drop the procs that use it (003), drop and recreate the type, then
--                  re-run 003 - and change the C# row builder in the same release.
-- REVERT           999_DropTCEnergyObjects.sql.
--
-- ⚠ CONTRACT (design §8.5). Core's StagedScopeWriter binds a TVP BY POSITION, so the C#
-- StagedScopeColumn list must match NAME + ORDER + TYPE exactly; a test parses this file to
-- pin it. A type never carries IsDeleted, ModifiedAtUtc, CreatedAtUtc, LoadToken or StagedAt:
-- the token is a proc parameter and the stamps are set by SQL. Header values that are not
-- rows (GDSR asofDay / toleranceLastChanged, DOP Last-Modified / ETag, the chart window)
-- travel as apply scope parameters (StagedScopeParameter), never as TVP columns.
-- Key columns are NOT NULL, so a NULL key fails at the TVP boundary as well as in the row
-- builder.
--
-- CLR types for the C# side: DATE -> DateTime; VARCHAR/NVARCHAR -> string; DECIMAL -> decimal;
-- BINARY(32) -> byte[]; SMALLINT -> short; BIT -> bool.
-- =====================================================================================

-- GDSR: 8 columns. One row per (gas day, field); 24 rows a day (§7.3).
IF (TYPE_ID(N'arm.GdsrValue_Type') IS NULL)
    BEGIN
        CREATE TYPE arm.GdsrValue_Type AS TABLE
        (
            GasDay             DATE          NOT NULL,
            Field              VARCHAR(40)   NOT NULL,
            Volume             DECIMAL(19,6) NULL,
            Prorated           DECIMAL(19,6) NULL,
            Eight              DECIMAL(19,6) NULL,
            VolumeDifference   DECIMAL(19,6) NULL,
            ProratedDifference DECIMAL(19,6) NULL,
            EightDifference    DECIMAL(19,6) NULL
        );
    END
GO

-- DOP: 9 columns, the design's order (§8.2). HistoryOrdinal is NULL for a JSON version and
-- 1..n (the row's position within its date, in file order) for the history file.
IF (TYPE_ID(N'arm.DopValue_Type') IS NULL)
    BEGIN
        CREATE TYPE arm.DopValue_Type AS TABLE
        (
            ScheduledDate  DATE          NOT NULL,
            ContentHash    BINARY(32)    NOT NULL,
            HistoryOrdinal SMALLINT      NULL,
            Area           VARCHAR(12)   NOT NULL,
            Metric         VARCHAR(8)    NOT NULL,
            RawText        NVARCHAR(200) NOT NULL,
            CanonicalText  NVARCHAR(200) NOT NULL,
            Value          DECIMAL(12,3) NULL,
            IsUnrestricted BIT           NOT NULL
        );
    END
GO

-- Chart: 27 columns, Gas Day then the 26 vendor columns in CSV order (API §6.1).
IF (TYPE_ID(N'arm.ChartDay_Type') IS NULL)
    BEGIN
        CREATE TYPE arm.ChartDay_Type AS TABLE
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
            OsdaAssumedHeatValue  DECIMAL(9,3)  NULL
        );
    END
GO
