/*
    2026-12-01 hotfix: GridStatus added fuel_mix.solar to nyiso_standardized_hourly.

    Symptom: every nyiso_standardized_hourly unit failed with
      "unknown field 'fuel_mix.solar' is not in the generated registry".
    Vendor metadata (GET /v1/datasets/nyiso_standardized_hourly, 2026-12-01) shows exactly one
    new column, DOUBLE PRECISION, with the key unchanged (interval_start_utc).

    001/002 are creation-guarded, so re-running them does NOT change existing objects. This
    script brings the live objects to what the regenerated 001/002/003 now create:
      1. ADD [fuel_mix_solar] FLOAT NULL to arm.nyiso_standardized_hourly (if missing);
      2. if the TVP type lacks the column, DROP the merge proc and the type (the proc is the
         type's only dependent; neither carries explicit grants, verified 2026-12-01);
      3. re-create the type - text copied verbatim from 002;
      4. re-create the merge proc - text copied verbatim from 003.

    Re-runnable: every step is guarded, so a run that stops part-way is finished by re-running.
    Run it while the GridStatusIO loader is NOT running (between steps 2 and 4 the NYISO merge
    proc does not exist). Then deploy the code change; the old binary would fail NYISO against
    the new type (its DataTable has one column fewer) - which it already does today.

    Arm-qualified throughout: dbo.nyiso_standardized_hourly in this database is the live
    incumbent and is not touched.
*/
USE [GridStatusIO];
GO

SET NOCOUNT ON;
SET XACT_ABORT ON;
GO

-- 1. Table column ----------------------------------------------------------------------
IF COL_LENGTH(N'arm.nyiso_standardized_hourly', N'fuel_mix_solar') IS NULL
BEGIN
    ALTER TABLE [arm].[nyiso_standardized_hourly] ADD [fuel_mix_solar] FLOAT NULL;
    PRINT 'Added arm.nyiso_standardized_hourly.fuel_mix_solar';
END
ELSE
    PRINT 'arm.nyiso_standardized_hourly.fuel_mix_solar already exists';
GO

-- 2. Drop the old type (and its only dependent, the merge proc) if it lacks the column ---
IF TYPE_ID(N'[arm].[nyiso_standardized_hourly_Type]') IS NOT NULL
   AND NOT EXISTS (SELECT 1
                   FROM sys.table_types tt
                   JOIN sys.columns c ON c.object_id = tt.type_table_object_id
                   WHERE tt.user_type_id = TYPE_ID(N'[arm].[nyiso_standardized_hourly_Type]')
                     AND c.name = N'fuel_mix_solar')
BEGIN
    IF OBJECT_ID(N'[arm].[usp_Merge_nyiso_standardized_hourly]', N'P') IS NOT NULL
        DROP PROCEDURE [arm].[usp_Merge_nyiso_standardized_hourly];
    DROP TYPE [arm].[nyiso_standardized_hourly_Type];
    PRINT 'Dropped the old arm.nyiso_standardized_hourly_Type and its merge proc';
END
GO

-- 3. Type (verbatim from 002) -----------------------------------------------------------
IF TYPE_ID(N'[arm].[nyiso_standardized_hourly_Type]') IS NULL
    CREATE TYPE [arm].[nyiso_standardized_hourly_Type] AS TABLE
    (
        [interval_start_local] DATETIME NULL,
        [interval_start_utc] DATETIME NOT NULL,
        [interval_end_local] DATETIME NULL,
        [interval_end_utc] DATETIME NULL,
        [load_forecast_load_forecast] FLOAT NULL,
        [net_load] FLOAT NULL,
        [renewables] FLOAT NULL,
        [renewables_to_load_ratio] FLOAT NULL,
        [load_load] FLOAT NULL,
        [load_capitl] FLOAT NULL,
        [load_centrl] FLOAT NULL,
        [load_dunwod] FLOAT NULL,
        [load_genese] FLOAT NULL,
        [load_hud_vl] FLOAT NULL,
        [load_longil] FLOAT NULL,
        [load_mhk_vl] FLOAT NULL,
        [load_millwd] FLOAT NULL,
        [load_nyc] FLOAT NULL,
        [load_north] FLOAT NULL,
        [load_west] FLOAT NULL,
        [fuel_mix_dual_fuel] FLOAT NULL,
        [fuel_mix_hydro] FLOAT NULL,
        [fuel_mix_natural_gas] FLOAT NULL,
        [fuel_mix_nuclear] FLOAT NULL,
        [fuel_mix_other_fossil_fuels] FLOAT NULL,
        [fuel_mix_other_renewables] FLOAT NULL,
        [fuel_mix_wind] FLOAT NULL,
        [btm_solar_system_btm_solar] FLOAT NULL,
        [btm_solar_capitl] FLOAT NULL,
        [btm_solar_centrl] FLOAT NULL,
        [btm_solar_dunwod] FLOAT NULL,
        [btm_solar_genese] FLOAT NULL,
        [btm_solar_hud_vl] FLOAT NULL,
        [btm_solar_longil] FLOAT NULL,
        [btm_solar_mhk_vl] FLOAT NULL,
        [btm_solar_millwd] FLOAT NULL,
        [btm_solar_nyc] FLOAT NULL,
        [btm_solar_north] FLOAT NULL,
        [btm_solar_west] FLOAT NULL,
        [fuel_mix_solar] FLOAT NULL,
        PRIMARY KEY ([interval_start_utc])
    );
GO

-- 4. Merge proc (verbatim from 003) -----------------------------------------------------
IF OBJECT_ID(N'[arm].[usp_Merge_nyiso_standardized_hourly]', N'P') IS NULL
    EXEC (N'CREATE PROCEDURE [arm].[usp_Merge_nyiso_standardized_hourly] AS BEGIN SET NOCOUNT ON; END');
GO
ALTER PROCEDURE [arm].[usp_Merge_nyiso_standardized_hourly]
    @Records [arm].[nyiso_standardized_hourly_Type] READONLY
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    MERGE [arm].[nyiso_standardized_hourly] AS t
    USING @Records AS s
       ON t.[interval_start_utc] = s.[interval_start_utc]
    WHEN MATCHED AND EXISTS (SELECT t.[interval_start_local], t.[interval_end_local], t.[interval_end_utc], t.[load_forecast_load_forecast], t.[net_load], t.[renewables], t.[renewables_to_load_ratio], t.[load_load], t.[load_capitl], t.[load_centrl], t.[load_dunwod], t.[load_genese], t.[load_hud_vl], t.[load_longil], t.[load_mhk_vl], t.[load_millwd], t.[load_nyc], t.[load_north], t.[load_west], t.[fuel_mix_dual_fuel], t.[fuel_mix_hydro], t.[fuel_mix_natural_gas], t.[fuel_mix_nuclear], t.[fuel_mix_other_fossil_fuels], t.[fuel_mix_other_renewables], t.[fuel_mix_wind], t.[btm_solar_system_btm_solar], t.[btm_solar_capitl], t.[btm_solar_centrl], t.[btm_solar_dunwod], t.[btm_solar_genese], t.[btm_solar_hud_vl], t.[btm_solar_longil], t.[btm_solar_mhk_vl], t.[btm_solar_millwd], t.[btm_solar_nyc], t.[btm_solar_north], t.[btm_solar_west], t.[fuel_mix_solar]
                             EXCEPT
                             SELECT s.[interval_start_local], s.[interval_end_local], s.[interval_end_utc], s.[load_forecast_load_forecast], s.[net_load], s.[renewables], s.[renewables_to_load_ratio], s.[load_load], s.[load_capitl], s.[load_centrl], s.[load_dunwod], s.[load_genese], s.[load_hud_vl], s.[load_longil], s.[load_mhk_vl], s.[load_millwd], s.[load_nyc], s.[load_north], s.[load_west], s.[fuel_mix_dual_fuel], s.[fuel_mix_hydro], s.[fuel_mix_natural_gas], s.[fuel_mix_nuclear], s.[fuel_mix_other_fossil_fuels], s.[fuel_mix_other_renewables], s.[fuel_mix_wind], s.[btm_solar_system_btm_solar], s.[btm_solar_capitl], s.[btm_solar_centrl], s.[btm_solar_dunwod], s.[btm_solar_genese], s.[btm_solar_hud_vl], s.[btm_solar_longil], s.[btm_solar_mhk_vl], s.[btm_solar_millwd], s.[btm_solar_nyc], s.[btm_solar_north], s.[btm_solar_west], s.[fuel_mix_solar])
        THEN UPDATE SET
            t.[interval_start_local] = s.[interval_start_local],
            t.[interval_end_local] = s.[interval_end_local],
            t.[interval_end_utc] = s.[interval_end_utc],
            t.[load_forecast_load_forecast] = s.[load_forecast_load_forecast],
            t.[net_load] = s.[net_load],
            t.[renewables] = s.[renewables],
            t.[renewables_to_load_ratio] = s.[renewables_to_load_ratio],
            t.[load_load] = s.[load_load],
            t.[load_capitl] = s.[load_capitl],
            t.[load_centrl] = s.[load_centrl],
            t.[load_dunwod] = s.[load_dunwod],
            t.[load_genese] = s.[load_genese],
            t.[load_hud_vl] = s.[load_hud_vl],
            t.[load_longil] = s.[load_longil],
            t.[load_mhk_vl] = s.[load_mhk_vl],
            t.[load_millwd] = s.[load_millwd],
            t.[load_nyc] = s.[load_nyc],
            t.[load_north] = s.[load_north],
            t.[load_west] = s.[load_west],
            t.[fuel_mix_dual_fuel] = s.[fuel_mix_dual_fuel],
            t.[fuel_mix_hydro] = s.[fuel_mix_hydro],
            t.[fuel_mix_natural_gas] = s.[fuel_mix_natural_gas],
            t.[fuel_mix_nuclear] = s.[fuel_mix_nuclear],
            t.[fuel_mix_other_fossil_fuels] = s.[fuel_mix_other_fossil_fuels],
            t.[fuel_mix_other_renewables] = s.[fuel_mix_other_renewables],
            t.[fuel_mix_wind] = s.[fuel_mix_wind],
            t.[btm_solar_system_btm_solar] = s.[btm_solar_system_btm_solar],
            t.[btm_solar_capitl] = s.[btm_solar_capitl],
            t.[btm_solar_centrl] = s.[btm_solar_centrl],
            t.[btm_solar_dunwod] = s.[btm_solar_dunwod],
            t.[btm_solar_genese] = s.[btm_solar_genese],
            t.[btm_solar_hud_vl] = s.[btm_solar_hud_vl],
            t.[btm_solar_longil] = s.[btm_solar_longil],
            t.[btm_solar_mhk_vl] = s.[btm_solar_mhk_vl],
            t.[btm_solar_millwd] = s.[btm_solar_millwd],
            t.[btm_solar_nyc] = s.[btm_solar_nyc],
            t.[btm_solar_north] = s.[btm_solar_north],
            t.[btm_solar_west] = s.[btm_solar_west],
            t.[fuel_mix_solar] = s.[fuel_mix_solar],
            t.[ModifiedAtUtc] = SYSUTCDATETIME()
    WHEN NOT MATCHED BY TARGET THEN
        INSERT ([interval_start_local], [interval_start_utc], [interval_end_local], [interval_end_utc], [load_forecast_load_forecast], [net_load], [renewables], [renewables_to_load_ratio], [load_load], [load_capitl], [load_centrl], [load_dunwod], [load_genese], [load_hud_vl], [load_longil], [load_mhk_vl], [load_millwd], [load_nyc], [load_north], [load_west], [fuel_mix_dual_fuel], [fuel_mix_hydro], [fuel_mix_natural_gas], [fuel_mix_nuclear], [fuel_mix_other_fossil_fuels], [fuel_mix_other_renewables], [fuel_mix_wind], [btm_solar_system_btm_solar], [btm_solar_capitl], [btm_solar_centrl], [btm_solar_dunwod], [btm_solar_genese], [btm_solar_hud_vl], [btm_solar_longil], [btm_solar_mhk_vl], [btm_solar_millwd], [btm_solar_nyc], [btm_solar_north], [btm_solar_west], [fuel_mix_solar])
        VALUES (s.[interval_start_local], s.[interval_start_utc], s.[interval_end_local], s.[interval_end_utc], s.[load_forecast_load_forecast], s.[net_load], s.[renewables], s.[renewables_to_load_ratio], s.[load_load], s.[load_capitl], s.[load_centrl], s.[load_dunwod], s.[load_genese], s.[load_hud_vl], s.[load_longil], s.[load_mhk_vl], s.[load_millwd], s.[load_nyc], s.[load_north], s.[load_west], s.[fuel_mix_dual_fuel], s.[fuel_mix_hydro], s.[fuel_mix_natural_gas], s.[fuel_mix_nuclear], s.[fuel_mix_other_fossil_fuels], s.[fuel_mix_other_renewables], s.[fuel_mix_wind], s.[btm_solar_system_btm_solar], s.[btm_solar_capitl], s.[btm_solar_centrl], s.[btm_solar_dunwod], s.[btm_solar_genese], s.[btm_solar_hud_vl], s.[btm_solar_longil], s.[btm_solar_mhk_vl], s.[btm_solar_millwd], s.[btm_solar_nyc], s.[btm_solar_north], s.[btm_solar_west], s.[fuel_mix_solar]);

    SELECT @@ROWCOUNT;
END
GO

-- Check ---------------------------------------------------------------------------------
SELECT
    (SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID(N'arm.nyiso_standardized_hourly') AND name = N'fuel_mix_solar') AS TableHasColumn,
    (SELECT COUNT(*) FROM sys.table_types tt JOIN sys.columns c ON c.object_id = tt.type_table_object_id
      WHERE tt.user_type_id = TYPE_ID(N'[arm].[nyiso_standardized_hourly_Type]') AND c.name = N'fuel_mix_solar') AS TypeHasColumn,
    (SELECT COUNT(*) FROM sys.sql_modules WHERE object_id = OBJECT_ID(N'arm.usp_Merge_nyiso_standardized_hourly')
      AND definition LIKE N'%fuel[_]mix[_]solar%') AS ProcUsesColumn;   -- expect 1, 1, 1
GO