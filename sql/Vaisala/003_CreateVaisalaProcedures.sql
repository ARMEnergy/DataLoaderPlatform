USE [Misc];
GO

-- =============================================================================
-- 003_CreateVaisalaProcedures.sql
-- Merge procedures for the two Vaisala loaders.
--   * vaisala.usp_MergeForecast3TierBlend (@Records vaisala.Forecast3TierBlendType) -> vaisala.Forecast_3TIER_Blend
--   * vaisala.usp_MergeForecastXweather   (@Records vaisala.ForecastXweatherType)   -> vaisala.Forecast_xweather
--
-- WHERE IT RUNS    ARMH-OPSDB01 / Misc. PRODUCTION WRITE when run against
--                  ARMH-OPSDB01: run by the owner, by hand, in SSMS.
-- ORDER            001 -> 002 -> 003. Run 001 and 002 first (the procs bind
--                  the 002 types and the 001 tables).
-- RE-RUNNABLE      CREATE OR ALTER: a re-run replaces the proc bodies and
--                  touches no data. (001 and 002 are creation-guarded.)
-- REVERT           999_DropVaisalaObjects.sql.
--
-- Spec: docs/design/Vaisala.md §2.4 (MISO's pattern, sql/MISO/003).
--
-- Each proc:
--   1. THROWs 50001 if @Records holds a duplicate key (compared under the
--      database collation and by instant, i.e. exactly as the MERGE would). It
--      never de-duplicates: a silent de-dup either destroys a real row or hides
--      that the key no longer holds. The TVP's own PRIMARY KEY (002) and the
--      reader (design §5.2 rule 5) fail first; this is defence in depth.
--   2. MERGEs on the PK into a CTE scoped to the batch's project value(s) and
--      its CreationTime MIN..MAX, so the plan seeks the clustered PK instead of
--      considering the whole table. Every batch row lies inside that scope, so
--      the scoping cannot hide a match. WHEN MATCHED updates only if a non-key
--      value really differs (NULL-safe EXCEPT test), and then refreshes
--      ModifiedAtUtc. CreatedAtUtc is never updated (insert default only).
--      WHEN NOT MATCHED BY TARGET inserts the source columns; both audit
--      columns take their defaults. No WHEN NOT MATCHED BY SOURCE: nothing is
--      ever deleted, so a unit's runs may arrive over several calls.
--   3. Returns ONE result set, one row, one INT column RecordsProcessed = rows
--      actually inserted or changed. SqlSinkBase reads it and needs an INT.
--      Runs are immutable (docs/apis/Vaisala.md §6), so a steady-state re-read
--      returns 0: correct, not a bug.
--
-- DATETIMEOFFSET equality, MIN/MAX and EXCEPT all compare the INSTANT, so the
-- offset the loader writes (Central) never decides a match.
-- No #temp tables (Misc's collation may differ from tempdb's).
-- =============================================================================

DECLARE @CurrentDb SYSNAME = DB_NAME();

IF (@CurrentDb <> N'Misc')
    BEGIN
        RAISERROR('003_CreateVaisalaProcedures: current database is %s, not Misc. Nothing was created.', 16, 1, @CurrentDb);
        SET NOEXEC ON;
    END
GO

-- -----------------------------------------------------------------------------
-- vaisala.usp_MergeForecast3TierBlend   key (Project, CreationTime, HourEndingAt)
-- -----------------------------------------------------------------------------
CREATE OR ALTER PROCEDURE vaisala.usp_MergeForecast3TierBlend
    @Records vaisala.Forecast3TierBlendType READONLY
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @DupProject      NVARCHAR(100),
            @DupCreationTime DATETIMEOFFSET(0),
            @DupHourEndingAt DATETIMEOFFSET(0),
            @DupCount        INT,
            @MinCreationTime DATETIMEOFFSET(0),
            @MaxCreationTime DATETIMEOFFSET(0),
            @Msg             NVARCHAR(2048);

    SELECT TOP (1) @DupProject = r.Project,
           @DupCreationTime = r.CreationTime,
           @DupHourEndingAt = r.HourEndingAt,
           @DupCount = COUNT(*)
        FROM @Records AS r
        GROUP BY r.Project, r.CreationTime, r.HourEndingAt
        HAVING COUNT(*) > 1
        ORDER BY r.Project, r.CreationTime, r.HourEndingAt;

    IF (@DupCount IS NOT NULL)
        BEGIN
            SET @Msg = N'vaisala.Forecast_3TIER_Blend: duplicate key in batch (Project='''
                     + @DupProject
                     + N''', CreationTime=' + CONVERT(NVARCHAR(40), @DupCreationTime, 126)
                     + N', HourEndingAt=' + CONVERT(NVARCHAR(40), @DupHourEndingAt, 126)
                     + N') occurs ' + CONVERT(NVARCHAR(10), @DupCount)
                     + N' times; nothing was written. The key no longer holds.';
            THROW 50001, @Msg, 1;
        END

    -- Scope the target to the batch's runs (design §2.4).
    SELECT @MinCreationTime = MIN(r.CreationTime),
           @MaxCreationTime = MAX(r.CreationTime)
        FROM @Records AS r;

    WITH tgt AS
    (
        SELECT f.Project, f.CreationTime, f.InitializationTime, f.HourEndingAt,
               f.PowerMW, f.PowerP5MW, f.PowerP10MW, f.PowerP50MW, f.PowerP90MW, f.PowerP95MW,
               f.PowerCapacityMW, f.RelativePower, f.GlobalTiltedIrradianceWm2,
               f.AirTemperatureC, f.AirPressurePa, f.WindSpeedMps, f.WindDirectionDeg,
               f.PrecipitationM, f.ModifiedAtUtc
            FROM vaisala.Forecast_3TIER_Blend AS f
            WHERE f.CreationTime >= @MinCreationTime
              AND f.CreationTime <= @MaxCreationTime
              AND f.Project IN (
                    SELECT r.Project
                        FROM @Records AS r
                  )
    )
    MERGE tgt AS t
    USING @Records AS s
        ON t.Project = s.Project
       AND t.CreationTime = s.CreationTime
       AND t.HourEndingAt = s.HourEndingAt
    WHEN MATCHED AND EXISTS (
            -- EXCEPT treats NULL as equal to NULL, so this yields a row only when
            -- a value genuinely differs (including into and out of NULL).
            SELECT t.InitializationTime,
                   t.PowerMW, t.PowerP5MW, t.PowerP10MW, t.PowerP50MW, t.PowerP90MW, t.PowerP95MW,
                   t.PowerCapacityMW, t.RelativePower, t.GlobalTiltedIrradianceWm2,
                   t.AirTemperatureC, t.AirPressurePa, t.WindSpeedMps, t.WindDirectionDeg,
                   t.PrecipitationM
            EXCEPT
            SELECT s.InitializationTime,
                   s.PowerMW, s.PowerP5MW, s.PowerP10MW, s.PowerP50MW, s.PowerP90MW, s.PowerP95MW,
                   s.PowerCapacityMW, s.RelativePower, s.GlobalTiltedIrradianceWm2,
                   s.AirTemperatureC, s.AirPressurePa, s.WindSpeedMps, s.WindDirectionDeg,
                   s.PrecipitationM
        ) THEN
        UPDATE SET
            t.InitializationTime        = s.InitializationTime,
            t.PowerMW                   = s.PowerMW,
            t.PowerP5MW                 = s.PowerP5MW,
            t.PowerP10MW                = s.PowerP10MW,
            t.PowerP50MW                = s.PowerP50MW,
            t.PowerP90MW                = s.PowerP90MW,
            t.PowerP95MW                = s.PowerP95MW,
            t.PowerCapacityMW           = s.PowerCapacityMW,
            t.RelativePower             = s.RelativePower,
            t.GlobalTiltedIrradianceWm2 = s.GlobalTiltedIrradianceWm2,
            t.AirTemperatureC           = s.AirTemperatureC,
            t.AirPressurePa             = s.AirPressurePa,
            t.WindSpeedMps              = s.WindSpeedMps,
            t.WindDirectionDeg          = s.WindDirectionDeg,
            t.PrecipitationM            = s.PrecipitationM,
            t.ModifiedAtUtc             = SYSUTCDATETIME()
    WHEN NOT MATCHED BY TARGET THEN
        INSERT (Project, CreationTime, InitializationTime, HourEndingAt,
                PowerMW, PowerP5MW, PowerP10MW, PowerP50MW, PowerP90MW, PowerP95MW,
                PowerCapacityMW, RelativePower, GlobalTiltedIrradianceWm2,
                AirTemperatureC, AirPressurePa, WindSpeedMps, WindDirectionDeg,
                PrecipitationM)
        VALUES (s.Project, s.CreationTime, s.InitializationTime, s.HourEndingAt,
                s.PowerMW, s.PowerP5MW, s.PowerP10MW, s.PowerP50MW, s.PowerP90MW, s.PowerP95MW,
                s.PowerCapacityMW, s.RelativePower, s.GlobalTiltedIrradianceWm2,
                s.AirTemperatureC, s.AirPressurePa, s.WindSpeedMps, s.WindDirectionDeg,
                s.PrecipitationM)
    -- @MinCreationTime/@MaxCreationTime are locals: recompile so the scoped seek
    -- is planned on their real values (and on the TVP's real row count).
    OPTION (RECOMPILE);

    SELECT CAST(@@ROWCOUNT AS INT) AS RecordsProcessed;
END
GO

-- -----------------------------------------------------------------------------
-- vaisala.usp_MergeForecastXweather   key (ProjectId, CreationTime, HourEndingAt)
-- ProjectName is a NON-key column: it is in the change test and the UPDATE, so
-- a renamed project updates its rows. It is compared with a binary collation so
-- a case-only rename counts as a change too (ERCOT's FuelMixFuel precedent);
-- every other non-key column is FLOAT, TINYINT or DATETIMEOFFSET.
-- -----------------------------------------------------------------------------
CREATE OR ALTER PROCEDURE vaisala.usp_MergeForecastXweather
    @Records vaisala.ForecastXweatherType READONLY
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @DupProjectId    UNIQUEIDENTIFIER,
            @DupCreationTime DATETIMEOFFSET(0),
            @DupHourEndingAt DATETIMEOFFSET(0),
            @DupCount        INT,
            @MinCreationTime DATETIMEOFFSET(0),
            @MaxCreationTime DATETIMEOFFSET(0),
            @Msg             NVARCHAR(2048);

    SELECT TOP (1) @DupProjectId = r.ProjectId,
           @DupCreationTime = r.CreationTime,
           @DupHourEndingAt = r.HourEndingAt,
           @DupCount = COUNT(*)
        FROM @Records AS r
        GROUP BY r.ProjectId, r.CreationTime, r.HourEndingAt
        HAVING COUNT(*) > 1
        ORDER BY r.ProjectId, r.CreationTime, r.HourEndingAt;

    IF (@DupCount IS NOT NULL)
        BEGIN
            SET @Msg = N'vaisala.Forecast_xweather: duplicate key in batch (ProjectId='
                     + CONVERT(NVARCHAR(36), @DupProjectId)
                     + N', CreationTime=' + CONVERT(NVARCHAR(40), @DupCreationTime, 126)
                     + N', HourEndingAt=' + CONVERT(NVARCHAR(40), @DupHourEndingAt, 126)
                     + N') occurs ' + CONVERT(NVARCHAR(10), @DupCount)
                     + N' times; nothing was written. The key no longer holds.';
            THROW 50001, @Msg, 1;
        END

    -- Scope the target to the batch's runs (design §2.4).
    SELECT @MinCreationTime = MIN(r.CreationTime),
           @MaxCreationTime = MAX(r.CreationTime)
        FROM @Records AS r;

    WITH tgt AS
    (
        SELECT f.ProjectId, f.ProjectName, f.CreationTime, f.InitializationTime, f.HourEndingAt,
               f.PowerMW, f.PowerCapacityMW, f.RelativePower,
               f.AirTemperatureC, f.AirPressurePa, f.WindSpeedMps, f.WindDirectionDeg,
               f.PrecipitationM, f.PrecipitationType, f.ModifiedAtUtc
            FROM vaisala.Forecast_xweather AS f
            WHERE f.CreationTime >= @MinCreationTime
              AND f.CreationTime <= @MaxCreationTime
              AND f.ProjectId IN (
                    SELECT r.ProjectId
                        FROM @Records AS r
                  )
    )
    MERGE tgt AS t
    USING @Records AS s
        ON t.ProjectId = s.ProjectId
       AND t.CreationTime = s.CreationTime
       AND t.HourEndingAt = s.HourEndingAt
    WHEN MATCHED AND EXISTS (
            -- NULL-safe change test; see usp_MergeForecast3TierBlend.
            SELECT t.ProjectName COLLATE Latin1_General_BIN2, t.InitializationTime,
                   t.PowerMW, t.PowerCapacityMW, t.RelativePower,
                   t.AirTemperatureC, t.AirPressurePa, t.WindSpeedMps, t.WindDirectionDeg,
                   t.PrecipitationM, t.PrecipitationType
            EXCEPT
            SELECT s.ProjectName COLLATE Latin1_General_BIN2, s.InitializationTime,
                   s.PowerMW, s.PowerCapacityMW, s.RelativePower,
                   s.AirTemperatureC, s.AirPressurePa, s.WindSpeedMps, s.WindDirectionDeg,
                   s.PrecipitationM, s.PrecipitationType
        ) THEN
        UPDATE SET
            t.ProjectName        = s.ProjectName,
            t.InitializationTime = s.InitializationTime,
            t.PowerMW            = s.PowerMW,
            t.PowerCapacityMW    = s.PowerCapacityMW,
            t.RelativePower      = s.RelativePower,
            t.AirTemperatureC    = s.AirTemperatureC,
            t.AirPressurePa      = s.AirPressurePa,
            t.WindSpeedMps       = s.WindSpeedMps,
            t.WindDirectionDeg   = s.WindDirectionDeg,
            t.PrecipitationM     = s.PrecipitationM,
            t.PrecipitationType  = s.PrecipitationType,
            t.ModifiedAtUtc      = SYSUTCDATETIME()
    WHEN NOT MATCHED BY TARGET THEN
        INSERT (ProjectId, ProjectName, CreationTime, InitializationTime, HourEndingAt,
                PowerMW, PowerCapacityMW, RelativePower,
                AirTemperatureC, AirPressurePa, WindSpeedMps, WindDirectionDeg,
                PrecipitationM, PrecipitationType)
        VALUES (s.ProjectId, s.ProjectName, s.CreationTime, s.InitializationTime, s.HourEndingAt,
                s.PowerMW, s.PowerCapacityMW, s.RelativePower,
                s.AirTemperatureC, s.AirPressurePa, s.WindSpeedMps, s.WindDirectionDeg,
                s.PrecipitationM, s.PrecipitationType)
    -- @MinCreationTime/@MaxCreationTime are locals: recompile so the scoped seek
    -- is planned on their real values (and on the TVP's real row count).
    OPTION (RECOMPILE);

    SELECT CAST(@@ROWCOUNT AS INT) AS RecordsProcessed;
END
GO

SET NOEXEC OFF;
GO
