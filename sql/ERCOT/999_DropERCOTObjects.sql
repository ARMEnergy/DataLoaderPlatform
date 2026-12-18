USE [ERCOT];
GO

-- =====================================================================================
-- ERCOT 999 - drop every [arm] object that 001-004 create.  ⚠ DESTRUCTIVE
--
-- WHERE IT RUNS    ARMH-OPSDB01 (or DEV) / database ERCOT. 🔒 Owner only.
-- WHAT IT CHANGES  Drops, in dependency order and by explicit [arm]-qualified name only:
--                    procs      usp_CompareArmToMako, usp_ValidateIntegrity, usp_ValidateLoad,
--                               usp_Apply_/usp_Stage_/usp_Discard_<T>Stage (13 tables),
--                               usp_RecordArchiveDocuments
--                    views      vw_Mako_* (13), the consumer vw_<T> (13)
--                    functions  fn_Mako_LfStudyArea, fn_Mako_LfWeatherZone, fn_Mako_Wpp,
--                               fn_Mako_SppGeo, fn_Mako_Sced, fn_CentralLabelEnd,
--                               fn_CentralInstant
--                    types      arm.<T>_Type (13)
--                    tables     the 13 _Stage tables, arm.StageHold, arm.ApplyLog, the 13 data
--                               tables, arm.AnnualDocument, arm.FuelMixMonthlyCapacity,
--                               arm.ArchiveDocument, arm.FuelMixFuel, arm.CentralCalendar
--                  It does NOT drop the database, the [arm] schema, the ARM\sqltask_svc user,
--                  or anything in Mako. Mako keeps everything the merges already wrote; the
--                  Mako procs DLP.merge_ercot, _sced and _dam_lmp would fail on their next call
--                  (they read ERCOT.arm.vw_Mako_*).
-- ORDER (§10)      Not part of the runbook: a teardown for a rebuild, or after retirement.
-- GUARDS           Refuses, changing nothing, unless ALL of these hold:
--                    * the current database is ERCOT;
--                    * no ENABLED core.AdditionalProcesses step runs Mako.DLP.merge_ercot,
--                      merge_ercot_sced or merge_ercot_dam_lmp (they read these objects after
--                      every run);
--                    * if any data, stage or log table holds rows, @Confirm below is set to the
--                      exact phrase;
--                    * both probes above actually ran: a probe that errors (no access, a
--                      renamed object, no VIEW DATABASE STATE) is itself a refusal, never a pass.
--                  The refusal prints the row counts it found.
-- REVERT           None: the arm rows are gone. Re-run 001-004 and let the loader's fill reload
--                  what the vendor still serves. ⚠ The fuel-mix dashboard serves only ~2 days, so
--                  arm.FuelMix history (and arm.FuelMixMonthlyCapacity) cannot be reloaded; the
--                  data endpoints reach back to 2023-12 only.
-- =====================================================================================

SET NOCOUNT ON;

-- ⚠ Set this to N'DROP ERCOT arm data' to drop tables that hold rows.
DECLARE @Confirm NVARCHAR(100) = N'';

DECLARE @Problems    NVARCHAR(2000) = N'',
        @StepEnabled INT            = 0,
        @Rows        BIGINT         = 0,
        @Counts      NVARCHAR(MAX);

IF (DB_NAME() <> N'ERCOT')
    BEGIN
        SET @Problems += N' The current database is not ERCOT.';
    END

-- Each probe fails CLOSED: if it errors (no access to DataLoaderPlatform, a renamed table or
-- column, no VIEW DATABASE STATE), the error becomes a problem and the script refuses, instead
-- of leaving @StepEnabled / @Rows at 0 and dropping as if the check had passed.
IF (DB_ID(N'DataLoaderPlatform') IS NOT NULL)
    BEGIN
        BEGIN TRY
            EXEC sp_executesql
                N'SELECT @n = COUNT(*)
                      FROM DataLoaderPlatform.core.AdditionalProcesses
                      WHERE ProcessText LIKE N''%merge[_]ercot%''
                        AND Enabled = 1;',
                N'@n INT OUTPUT',
                @n = @StepEnabled OUTPUT;
        END TRY
        BEGIN CATCH
            SET @Problems += CONCAT(N' Could not check DataLoaderPlatform.core.AdditionalProcesses for an enabled merge_ercot step (',
                                    LEFT(ERROR_MESSAGE(), 300), N'); fix the access or check it by hand, then re-run.');
        END CATCH
    END
ELSE
    BEGIN
        PRINT N'999: no DataLoaderPlatform database on this server, so no core.AdditionalProcesses step can run the ERCOT merges.';
    END

IF (@StepEnabled IS NULL OR @StepEnabled > 0)
    BEGIN
        SET @Problems += N' An enabled core.AdditionalProcesses step still runs Mako.DLP.merge_ercot[_sced|_dam_lmp] (or the count came back empty); disable all three first.';
    END

-- Data, stage and log tables only: the reference seeds (CentralCalendar, FuelMixFuel) always
-- hold rows and are re-created by 001.
BEGIN TRY
    SELECT @Rows = ISNULL(SUM(ps.row_count), 0),
           @Counts = STRING_AGG(CAST(CONCAT(OBJECT_SCHEMA_NAME(ps.object_id), N'.', OBJECT_NAME(ps.object_id), N'=', ps.row_count) AS NVARCHAR(MAX)), N', ')
        FROM sys.dm_db_partition_stats AS ps
        WHERE ps.index_id IN (0, 1)
          AND ps.row_count > 0
          AND ps.object_id IN (
                OBJECT_ID(N'arm.ActualSystemLoad'),
                OBJECT_ID(N'arm.LoadForecastWeatherZone'),
                OBJECT_ID(N'arm.LoadForecastStudyArea'),
                OBJECT_ID(N'arm.WindPowerForecast'),
                OBJECT_ID(N'arm.SolarPowerForecast'),
                OBJECT_ID(N'arm.DamSettlementPointPrice'),
                OBJECT_ID(N'arm.DamHourlyLmp'),
                OBJECT_ID(N'arm.ScedLmp'),
                OBJECT_ID(N'arm.RtmHubZonePrice'),
                OBJECT_ID(N'arm.DamHubZonePrice'),
                OBJECT_ID(N'arm.FuelMix'),
                OBJECT_ID(N'arm.PriceCorrection'),
                OBJECT_ID(N'arm.ScedPriceCorrection'),
                OBJECT_ID(N'arm.AnnualDocument'),
                OBJECT_ID(N'arm.FuelMixMonthlyCapacity'),
                OBJECT_ID(N'arm.ArchiveDocument'),
                OBJECT_ID(N'arm.ApplyLog'),
                OBJECT_ID(N'arm.StageHold'),
                OBJECT_ID(N'arm.ActualSystemLoad_Stage'),
                OBJECT_ID(N'arm.LoadForecastWeatherZone_Stage'),
                OBJECT_ID(N'arm.LoadForecastStudyArea_Stage'),
                OBJECT_ID(N'arm.WindPowerForecast_Stage'),
                OBJECT_ID(N'arm.SolarPowerForecast_Stage'),
                OBJECT_ID(N'arm.DamSettlementPointPrice_Stage'),
                OBJECT_ID(N'arm.DamHourlyLmp_Stage'),
                OBJECT_ID(N'arm.ScedLmp_Stage'),
                OBJECT_ID(N'arm.RtmHubZonePrice_Stage'),
                OBJECT_ID(N'arm.DamHubZonePrice_Stage'),
                OBJECT_ID(N'arm.FuelMix_Stage'),
                OBJECT_ID(N'arm.PriceCorrection_Stage'),
                OBJECT_ID(N'arm.ScedPriceCorrection_Stage')
              );
END TRY
BEGIN CATCH
    SET @Rows = NULL;
    SET @Problems += CONCAT(N' Could not count the arm table rows in sys.dm_db_partition_stats (', LEFT(ERROR_MESSAGE(), 300),
                            N'); it needs VIEW DATABASE STATE. Nothing is dropped unchecked.');
END CATCH

IF (@Rows > 0 AND @Confirm <> N'DROP ERCOT arm data')
    BEGIN
        SET @Problems += CONCAT(N' The arm tables hold ', @Rows, N' row(s) (', LEFT(@Counts, 1500), N'); set @Confirm to confirm.');
    END

IF (@Problems <> N'')
    BEGIN
        RAISERROR(N'999 refused, nothing dropped:%s', 16, 1, @Problems);
        SET NOEXEC ON;
    END
ELSE
    BEGIN
        PRINT CONCAT(N'999: dropping the ERCOT arm objects (', @Rows, N' data/stage/log row(s)).');
    END
GO

DROP PROCEDURE IF EXISTS arm.usp_CompareArmToMako;
DROP PROCEDURE IF EXISTS arm.usp_ValidateIntegrity;
DROP PROCEDURE IF EXISTS arm.usp_ValidateLoad;
DROP PROCEDURE IF EXISTS arm.usp_Apply_ActualSystemLoad;
DROP PROCEDURE IF EXISTS arm.usp_Stage_ActualSystemLoad;
DROP PROCEDURE IF EXISTS arm.usp_Discard_ActualSystemLoadStage;
DROP PROCEDURE IF EXISTS arm.usp_Apply_LoadForecastWeatherZone;
DROP PROCEDURE IF EXISTS arm.usp_Stage_LoadForecastWeatherZone;
DROP PROCEDURE IF EXISTS arm.usp_Discard_LoadForecastWeatherZoneStage;
DROP PROCEDURE IF EXISTS arm.usp_Apply_LoadForecastStudyArea;
DROP PROCEDURE IF EXISTS arm.usp_Stage_LoadForecastStudyArea;
DROP PROCEDURE IF EXISTS arm.usp_Discard_LoadForecastStudyAreaStage;
DROP PROCEDURE IF EXISTS arm.usp_Apply_WindPowerForecast;
DROP PROCEDURE IF EXISTS arm.usp_Stage_WindPowerForecast;
DROP PROCEDURE IF EXISTS arm.usp_Discard_WindPowerForecastStage;
DROP PROCEDURE IF EXISTS arm.usp_Apply_SolarPowerForecast;
DROP PROCEDURE IF EXISTS arm.usp_Stage_SolarPowerForecast;
DROP PROCEDURE IF EXISTS arm.usp_Discard_SolarPowerForecastStage;
DROP PROCEDURE IF EXISTS arm.usp_Apply_DamSettlementPointPrice;
DROP PROCEDURE IF EXISTS arm.usp_Stage_DamSettlementPointPrice;
DROP PROCEDURE IF EXISTS arm.usp_Discard_DamSettlementPointPriceStage;
DROP PROCEDURE IF EXISTS arm.usp_Apply_DamHourlyLmp;
DROP PROCEDURE IF EXISTS arm.usp_Stage_DamHourlyLmp;
DROP PROCEDURE IF EXISTS arm.usp_Discard_DamHourlyLmpStage;
DROP PROCEDURE IF EXISTS arm.usp_Apply_ScedLmp;
DROP PROCEDURE IF EXISTS arm.usp_Stage_ScedLmp;
DROP PROCEDURE IF EXISTS arm.usp_Discard_ScedLmpStage;
DROP PROCEDURE IF EXISTS arm.usp_Apply_RtmHubZonePrice;
DROP PROCEDURE IF EXISTS arm.usp_Stage_RtmHubZonePrice;
DROP PROCEDURE IF EXISTS arm.usp_Discard_RtmHubZonePriceStage;
DROP PROCEDURE IF EXISTS arm.usp_Apply_DamHubZonePrice;
DROP PROCEDURE IF EXISTS arm.usp_Stage_DamHubZonePrice;
DROP PROCEDURE IF EXISTS arm.usp_Discard_DamHubZonePriceStage;
DROP PROCEDURE IF EXISTS arm.usp_Apply_FuelMix;
DROP PROCEDURE IF EXISTS arm.usp_Stage_FuelMix;
DROP PROCEDURE IF EXISTS arm.usp_Discard_FuelMixStage;
DROP PROCEDURE IF EXISTS arm.usp_Apply_PriceCorrection;
DROP PROCEDURE IF EXISTS arm.usp_Stage_PriceCorrection;
DROP PROCEDURE IF EXISTS arm.usp_Discard_PriceCorrectionStage;
DROP PROCEDURE IF EXISTS arm.usp_Apply_ScedPriceCorrection;
DROP PROCEDURE IF EXISTS arm.usp_Stage_ScedPriceCorrection;
DROP PROCEDURE IF EXISTS arm.usp_Discard_ScedPriceCorrectionStage;
DROP PROCEDURE IF EXISTS arm.usp_RecordArchiveDocuments;
GO

DROP VIEW IF EXISTS arm.vw_Mako_ActualSystemLoad;
DROP VIEW IF EXISTS arm.vw_Mako_LfStudyArea;
DROP VIEW IF EXISTS arm.vw_Mako_LfWeatherZone;
DROP VIEW IF EXISTS arm.vw_Mako_Wpp;
DROP VIEW IF EXISTS arm.vw_Mako_SppGeo;
DROP VIEW IF EXISTS arm.vw_Mako_FuelMix;
DROP VIEW IF EXISTS arm.vw_Mako_DamSpp;
DROP VIEW IF EXISTS arm.vw_Mako_DamHubZone;
DROP VIEW IF EXISTS arm.vw_Mako_RtmHubZone;
DROP VIEW IF EXISTS arm.vw_Mako_PriceCorrection;
DROP VIEW IF EXISTS arm.vw_Mako_ScedPriceCorrection;
DROP VIEW IF EXISTS arm.vw_Mako_Sced;
DROP VIEW IF EXISTS arm.vw_Mako_DamLmp;
DROP VIEW IF EXISTS arm.vw_ActualSystemLoad;
DROP VIEW IF EXISTS arm.vw_LoadForecastWeatherZone;
DROP VIEW IF EXISTS arm.vw_LoadForecastStudyArea;
DROP VIEW IF EXISTS arm.vw_WindPowerForecast;
DROP VIEW IF EXISTS arm.vw_SolarPowerForecast;
DROP VIEW IF EXISTS arm.vw_DamSettlementPointPrice;
DROP VIEW IF EXISTS arm.vw_DamHourlyLmp;
DROP VIEW IF EXISTS arm.vw_ScedLmp;
DROP VIEW IF EXISTS arm.vw_RtmHubZonePrice;
DROP VIEW IF EXISTS arm.vw_DamHubZonePrice;
DROP VIEW IF EXISTS arm.vw_FuelMix;
DROP VIEW IF EXISTS arm.vw_PriceCorrection;
DROP VIEW IF EXISTS arm.vw_ScedPriceCorrection;
GO

-- After the views that select from them.
DROP FUNCTION IF EXISTS arm.fn_Mako_LfStudyArea;
DROP FUNCTION IF EXISTS arm.fn_Mako_LfWeatherZone;
DROP FUNCTION IF EXISTS arm.fn_Mako_Wpp;
DROP FUNCTION IF EXISTS arm.fn_Mako_SppGeo;
DROP FUNCTION IF EXISTS arm.fn_Mako_Sced;
DROP FUNCTION IF EXISTS arm.fn_CentralLabelEnd;
DROP FUNCTION IF EXISTS arm.fn_CentralInstant;
GO

DROP TYPE IF EXISTS arm.ActualSystemLoad_Type;
DROP TYPE IF EXISTS arm.LoadForecastWeatherZone_Type;
DROP TYPE IF EXISTS arm.LoadForecastStudyArea_Type;
DROP TYPE IF EXISTS arm.WindPowerForecast_Type;
DROP TYPE IF EXISTS arm.SolarPowerForecast_Type;
DROP TYPE IF EXISTS arm.DamSettlementPointPrice_Type;
DROP TYPE IF EXISTS arm.DamHourlyLmp_Type;
DROP TYPE IF EXISTS arm.ScedLmp_Type;
DROP TYPE IF EXISTS arm.RtmHubZonePrice_Type;
DROP TYPE IF EXISTS arm.DamHubZonePrice_Type;
DROP TYPE IF EXISTS arm.FuelMix_Type;
DROP TYPE IF EXISTS arm.PriceCorrection_Type;
DROP TYPE IF EXISTS arm.ScedPriceCorrection_Type;
GO

DROP TABLE IF EXISTS arm.ActualSystemLoad_Stage;
DROP TABLE IF EXISTS arm.LoadForecastWeatherZone_Stage;
DROP TABLE IF EXISTS arm.LoadForecastStudyArea_Stage;
DROP TABLE IF EXISTS arm.WindPowerForecast_Stage;
DROP TABLE IF EXISTS arm.SolarPowerForecast_Stage;
DROP TABLE IF EXISTS arm.DamSettlementPointPrice_Stage;
DROP TABLE IF EXISTS arm.DamHourlyLmp_Stage;
DROP TABLE IF EXISTS arm.ScedLmp_Stage;
DROP TABLE IF EXISTS arm.RtmHubZonePrice_Stage;
DROP TABLE IF EXISTS arm.DamHubZonePrice_Stage;
DROP TABLE IF EXISTS arm.FuelMix_Stage;
DROP TABLE IF EXISTS arm.PriceCorrection_Stage;
DROP TABLE IF EXISTS arm.ScedPriceCorrection_Stage;
DROP TABLE IF EXISTS arm.StageHold;
DROP TABLE IF EXISTS arm.ApplyLog;
DROP TABLE IF EXISTS arm.ActualSystemLoad;
DROP TABLE IF EXISTS arm.LoadForecastWeatherZone;
DROP TABLE IF EXISTS arm.LoadForecastStudyArea;
DROP TABLE IF EXISTS arm.WindPowerForecast;
DROP TABLE IF EXISTS arm.SolarPowerForecast;
DROP TABLE IF EXISTS arm.DamSettlementPointPrice;
DROP TABLE IF EXISTS arm.DamHourlyLmp;
DROP TABLE IF EXISTS arm.ScedLmp;
DROP TABLE IF EXISTS arm.RtmHubZonePrice;
DROP TABLE IF EXISTS arm.DamHubZonePrice;
DROP TABLE IF EXISTS arm.FuelMix;
DROP TABLE IF EXISTS arm.PriceCorrection;
DROP TABLE IF EXISTS arm.ScedPriceCorrection;
DROP TABLE IF EXISTS arm.AnnualDocument;
DROP TABLE IF EXISTS arm.FuelMixMonthlyCapacity;
DROP TABLE IF EXISTS arm.ArchiveDocument;
DROP TABLE IF EXISTS arm.FuelMixFuel;
DROP TABLE IF EXISTS arm.CentralCalendar;
GO

SET NOEXEC OFF;
GO
