USE [Eurostat];
GO

-- =====================================================================================
-- Eurostat 002 - table-valued parameter types (the stage and apply contract)
--
-- WHERE IT RUNS    ARMH-OPSDB01 (DEV first) / database Eurostat.
-- WHAT IT CHANGES  Creates, in [arm]:
--                    nrg_cb_gasm_Type, nrg_ti_gasm_Type, nrg_te_gasm_Type, nrg_cb_pem_Type,
--                    nrg_chdd_m_Type     one cell per row (usp_Stage_<ds> @Records)
--                    DimensionCode_Type  the release's codes + EN labels (usp_Apply_<ds> @Codes)
--                    StatusLabel_Type    the release's status labels (usp_Apply_<ds> @StatusLabels)
-- ORDER (§10)      Step 2, after 001 and before 003 (the procs take these types).
-- RE-RUNNABLE      Creation-guarded: re-running never alters an existing type. To change a
--                  type, drop the procs that use it (003), drop and recreate the type, then
--                  re-run 003 - and change the C# row builder in the same release.
-- REVERT           999_DropEurostatObjects.sql.
--
-- ⚠ CONTRACT (design §8.3). A cell type holds exactly the vendor columns of its arm table, in
-- table order: the dimension codes in CUBE ORDER, then Period, ObsValue, ObsFlag, ConfStatus,
-- with the same types. It never carries ReleaseUpdatedAt, WithdrawnReason, IsDeleted,
-- ModifiedAtUtc, CreatedAtUtc, LoadToken or StagedAt: the token is a proc parameter and the
-- rest are set by SQL. The C# DataTable must match NAME + ORDER + TYPE exactly (a TVP binds by
-- position); a test parses this file to pin it. Key columns are NOT NULL, so a NULL key fails
-- at the TVP boundary as well as in the row builder.
--   Period     DATE, the first day of the YYYY-MM month
--   ObsValue   DECIMAL(19,6), parsed as decimal from the JSON text; NULL = status-only cell
--   ObsFlag    the status string left of the first '|' (empty -> NULL), e.g. p, bp
--   ConfStatus the status string right of the first '|' (absent or empty -> NULL), e.g. C
-- DimensionCode_Type.DimensionId is the JSON-stat `id` entry as published (freq, nrg_bal,
-- siec, partner, unit, indic_nrg, geo); `time` is never passed. Its PK rejects a duplicate
-- code at the TVP boundary.
-- =====================================================================================

-- nrg_cb_gasm: 9 columns
IF (TYPE_ID(N'arm.nrg_cb_gasm_Type') IS NULL)
    BEGIN
        CREATE TYPE arm.nrg_cb_gasm_Type AS TABLE
        (
            Freq       VARCHAR(20)   NOT NULL,
            NrgBal     VARCHAR(20)   NOT NULL,
            Siec       VARCHAR(20)   NOT NULL,
            Unit       VARCHAR(20)   NOT NULL,
            Geo        VARCHAR(20)   NOT NULL,
            Period     DATE          NOT NULL,
            ObsValue   DECIMAL(19,6) NULL,
            ObsFlag    VARCHAR(10)   NULL,
            ConfStatus VARCHAR(4)    NULL
        );
    END
GO

-- nrg_ti_gasm: 9 columns
IF (TYPE_ID(N'arm.nrg_ti_gasm_Type') IS NULL)
    BEGIN
        CREATE TYPE arm.nrg_ti_gasm_Type AS TABLE
        (
            Freq       VARCHAR(20)   NOT NULL,
            Siec       VARCHAR(20)   NOT NULL,
            Partner    VARCHAR(20)   NOT NULL,
            Unit       VARCHAR(20)   NOT NULL,
            Geo        VARCHAR(20)   NOT NULL,
            Period     DATE          NOT NULL,
            ObsValue   DECIMAL(19,6) NULL,
            ObsFlag    VARCHAR(10)   NULL,
            ConfStatus VARCHAR(4)    NULL
        );
    END
GO

-- nrg_te_gasm: 9 columns (same shape as nrg_ti_gasm; a separate type per table)
IF (TYPE_ID(N'arm.nrg_te_gasm_Type') IS NULL)
    BEGIN
        CREATE TYPE arm.nrg_te_gasm_Type AS TABLE
        (
            Freq       VARCHAR(20)   NOT NULL,
            Siec       VARCHAR(20)   NOT NULL,
            Partner    VARCHAR(20)   NOT NULL,
            Unit       VARCHAR(20)   NOT NULL,
            Geo        VARCHAR(20)   NOT NULL,
            Period     DATE          NOT NULL,
            ObsValue   DECIMAL(19,6) NULL,
            ObsFlag    VARCHAR(10)   NULL,
            ConfStatus VARCHAR(4)    NULL
        );
    END
GO

-- nrg_cb_pem: 8 columns
IF (TYPE_ID(N'arm.nrg_cb_pem_Type') IS NULL)
    BEGIN
        CREATE TYPE arm.nrg_cb_pem_Type AS TABLE
        (
            Freq       VARCHAR(20)   NOT NULL,
            Siec       VARCHAR(20)   NOT NULL,
            Unit       VARCHAR(20)   NOT NULL,
            Geo        VARCHAR(20)   NOT NULL,
            Period     DATE          NOT NULL,
            ObsValue   DECIMAL(19,6) NULL,
            ObsFlag    VARCHAR(10)   NULL,
            ConfStatus VARCHAR(4)    NULL
        );
    END
GO

-- nrg_chdd_m: 8 columns
IF (TYPE_ID(N'arm.nrg_chdd_m_Type') IS NULL)
    BEGIN
        CREATE TYPE arm.nrg_chdd_m_Type AS TABLE
        (
            Freq       VARCHAR(20)   NOT NULL,
            Unit       VARCHAR(20)   NOT NULL,
            IndicNrg   VARCHAR(20)   NOT NULL,
            Geo        VARCHAR(20)   NOT NULL,
            Period     DATE          NOT NULL,
            ObsValue   DECIMAL(19,6) NULL,
            ObsFlag    VARCHAR(10)   NULL,
            ConfStatus VARCHAR(4)    NULL
        );
    END
GO

-- The release's non-time codes with their EN labels and category positions: 4 columns
IF (TYPE_ID(N'arm.DimensionCode_Type') IS NULL)
    BEGIN
        CREATE TYPE arm.DimensionCode_Type AS TABLE
        (
            DimensionId VARCHAR(20)   NOT NULL,
            Code        VARCHAR(20)   NOT NULL,
            LabelEn     NVARCHAR(150) NOT NULL,
            Position    INT           NOT NULL,
            PRIMARY KEY (DimensionId, Code)
        );
    END
GO

-- extension.status.label: 2 columns
IF (TYPE_ID(N'arm.StatusLabel_Type') IS NULL)
    BEGIN
        CREATE TYPE arm.StatusLabel_Type AS TABLE
        (
            Status  VARCHAR(16)   NOT NULL,
            LabelEn NVARCHAR(200) NOT NULL,
            PRIMARY KEY (Status)
        );
    END
GO
