-- =====================================================================================
-- Hyperion hotfix 2026-12-03: widen the arm columns whose vendor values no longer fit
-- dbo's type. Run ONCE on a database where 001/002/003 were already deployed, then re-run
-- 002 and 003 (both are creation-guarded / CREATE-then-ALTER, so they only recreate what
-- this script dropped). On a fresh database just run 001/002/003: they already carry the
-- new types and this script is a no-op.
--
-- Why (live-verified 2026-12-03, docs\apis\Hyperion.md):
--   * rigs.wellpad_id is a string and ~23% are 'C'-prefixed ('C14924'): arm.Rigs.Wellpad_Id
--     INT -> VARCHAR(50) (it is in the PK, so the PK is rebuilt). arm.Completions follows.
--   * productionbywell.*_daily is monthly / days in month (6.966666666666667):
--     arm.ProductionByWell.Gas_Daily/Oil_Daily/Water_Daily INT -> FLOAT.
--   Every change is a WIDENING; no stored value changes.
--
-- A TVP type cannot be altered, so the three affected types are dropped together with the
-- merge procs that reference them; 002 and 003 recreate them from the regenerated shapes.
-- Touches [arm] only. Re-runnable: each step checks the current type first.
-- =====================================================================================

USE [Hyperion];
GO

SET XACT_ABORT ON;
SET NOCOUNT ON;
GO

BEGIN TRANSACTION;

-- arm.Rigs.Wellpad_Id: INT NOT NULL (PK column) -> VARCHAR(50) NOT NULL
IF EXISTS (SELECT 1 FROM sys.columns
           WHERE object_id = OBJECT_ID(N'[arm].[Rigs]') AND name = N'Wellpad_Id' AND TYPE_NAME(user_type_id) = N'int')
BEGIN
    ALTER TABLE [arm].[Rigs] DROP CONSTRAINT [PK_arm_Rigs];
    ALTER TABLE [arm].[Rigs] ALTER COLUMN [Wellpad_Id] VARCHAR(50) NOT NULL;
    ALTER TABLE [arm].[Rigs] ADD CONSTRAINT [PK_arm_Rigs] PRIMARY KEY CLUSTERED ([date], [Wellpad_Id]);
    PRINT N'arm.Rigs.Wellpad_Id widened to VARCHAR(50); PK_arm_Rigs rebuilt.';
END

-- arm.Completions.Wellpad_Id: INT NULL -> VARCHAR(50) NULL
IF EXISTS (SELECT 1 FROM sys.columns
           WHERE object_id = OBJECT_ID(N'[arm].[Completions]') AND name = N'Wellpad_Id' AND TYPE_NAME(user_type_id) = N'int')
BEGIN
    ALTER TABLE [arm].[Completions] ALTER COLUMN [Wellpad_Id] VARCHAR(50) NULL;
    PRINT N'arm.Completions.Wellpad_Id widened to VARCHAR(50).';
END

-- arm.ProductionByWell.*_Daily: INT NULL -> FLOAT NULL
IF EXISTS (SELECT 1 FROM sys.columns
           WHERE object_id = OBJECT_ID(N'[arm].[ProductionByWell]') AND name = N'Gas_Daily' AND TYPE_NAME(user_type_id) = N'int')
    ALTER TABLE [arm].[ProductionByWell] ALTER COLUMN [Gas_Daily] FLOAT NULL;
IF EXISTS (SELECT 1 FROM sys.columns
           WHERE object_id = OBJECT_ID(N'[arm].[ProductionByWell]') AND name = N'Oil_Daily' AND TYPE_NAME(user_type_id) = N'int')
    ALTER TABLE [arm].[ProductionByWell] ALTER COLUMN [Oil_Daily] FLOAT NULL;
IF EXISTS (SELECT 1 FROM sys.columns
           WHERE object_id = OBJECT_ID(N'[arm].[ProductionByWell]') AND name = N'Water_Daily' AND TYPE_NAME(user_type_id) = N'int')
    ALTER TABLE [arm].[ProductionByWell] ALTER COLUMN [Water_Daily] FLOAT NULL;

-- The TVP types still carry INT: drop them (and the procs bound to them) for 002/003 to recreate.
IF EXISTS (SELECT 1 FROM sys.table_types tt JOIN sys.columns c ON c.object_id = tt.type_table_object_id
           WHERE tt.schema_id = SCHEMA_ID(N'arm') AND tt.name = N'Rigs_Type' AND c.name = N'Wellpad_Id' AND TYPE_NAME(c.user_type_id) = N'int')
BEGIN
    DROP PROCEDURE IF EXISTS [arm].[usp_Merge_Rigs];
    DROP TYPE [arm].[Rigs_Type];
    PRINT N'arm.Rigs_Type and arm.usp_Merge_Rigs dropped: re-run 002 and 003.';
END
IF EXISTS (SELECT 1 FROM sys.table_types tt JOIN sys.columns c ON c.object_id = tt.type_table_object_id
           WHERE tt.schema_id = SCHEMA_ID(N'arm') AND tt.name = N'Completions_Type' AND c.name = N'Wellpad_Id' AND TYPE_NAME(c.user_type_id) = N'int')
BEGIN
    DROP PROCEDURE IF EXISTS [arm].[usp_Merge_Completions];
    DROP TYPE [arm].[Completions_Type];
    PRINT N'arm.Completions_Type and arm.usp_Merge_Completions dropped: re-run 002 and 003.';
END
IF EXISTS (SELECT 1 FROM sys.table_types tt JOIN sys.columns c ON c.object_id = tt.type_table_object_id
           WHERE tt.schema_id = SCHEMA_ID(N'arm') AND tt.name = N'ProductionByWell_Type' AND c.name = N'Oil_Daily' AND TYPE_NAME(c.user_type_id) = N'int')
BEGIN
    DROP PROCEDURE IF EXISTS [arm].[usp_Merge_ProductionByWell];
    DROP TYPE [arm].[ProductionByWell_Type];
    PRINT N'arm.ProductionByWell_Type and arm.usp_Merge_ProductionByWell dropped: re-run 002 and 003.';
END

COMMIT;
GO
