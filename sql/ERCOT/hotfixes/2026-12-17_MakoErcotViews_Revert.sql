USE [Mako];
GO

-- =====================================================================================
-- ERCOT EH7 REVERT - restores the ten views that EH7 (2026-12-17_MakoErcotViews.sql) re-creates, to
-- their production definitions as captured read-only on 2026-12-17
-- (scratchpad\probes\ERCOT\verify\defs_exact\<schema>.<view>.sql, from sys.sql_modules).
-- Not touched here: ercot.V_Actual_System_Load_by_Forecast_Zone (EH7 only refreshes it) and the two
-- correction views (new in EH1; they stay).
--
-- WHERE IT RUNS    ARMH-OPSDB01 / Mako. 🔒 PROD write: owner / DBA only.
-- ORDER            Only to undo EH7. Not part of the forward runbook.
-- ⚠ WHEN           Only while every ERCOT merge step is disabled: before the switch (§10 step 8), or
--                  as part of a full rollback (§9.7). The script refuses otherwise. What the restored
--                  views show:
--                  - vendor.v_ERCOT_LMPSROSNODENP INNER JOINs vendor.ExcelParser_Info_Log again, so it
--                    HIDES every row the merge wrote (ReportId NULL), i.e. everything since the switch;
--                  - the four forecast views drop PostedRepeatFlag, so a fall-back day's two hour-01
--                    postings look like one posting with duplicate rows;
--                  - ercot.V_Fuel_Mix drops DSTFlag and the two storage columns, so the fall-back
--                    hour's two 01:xx intervals look like duplicates;
--                  - the four REAL price views return raw REAL again (32.200000762939453, not 32.2),
--                    typed real.
-- WHAT IT CHANGES  CREATE OR ALTER of the ten views, in ONE transaction (permissions are kept). The
--                  tables keep every EH1-EH5 change. The bodies are verbatim from the capture, leading
--                  blank lines included; only "CREATE" became "CREATE OR ALTER".
-- GUARD            Refuses (RAISERROR + NOEXEC), changing nothing, if a transaction is already open in
--                  the session; if any core.AdditionalProcesses step running DLP.merge_ercot* is
--                  enabled, or that cannot be read (fails closed); or unless each view is EH7-patched
--                  (DLP_ERCOT_EH7 in its text) or already this revert's text. It captures every
--                  object-level permission on the ten views first. An error in any batch rolls
--                  everything back (XACT_ABORT) and stops the rest. Post-checks: each stored text must
--                  hash to this revert's text (else ROLLBACK, THROW 51739) and every captured
--                  permission must still exist (else ROLLBACK, THROW 51729); only then COMMIT.
-- RE-RUNNABLE      Yes. EH7 can be run again afterwards.
-- Each view batch below is exactly the captured definition (only CREATE -> CREATE OR ALTER);
-- this header is its own batch so that no comment is stored in a definition.
-- =====================================================================================
GO
SET IMPLICIT_TRANSACTIONS OFF;
SET XACT_ABORT ON;

DECLARE @Bad         NVARCHAR(MAX),
        @StepEnabled INT = NULL;

IF (OBJECT_ID(N'tempdb..#ErcotEh7RevertViews') IS NOT NULL)
    BEGIN
        DROP TABLE #ErcotEh7RevertViews;
    END

CREATE TABLE #ErcotEh7RevertViews
(
    ViewName       NVARCHAR(256)  NOT NULL PRIMARY KEY,
    RevertedSha256 VARBINARY(32)  NOT NULL
);

INSERT INTO #ErcotEh7RevertViews (ViewName, RevertedSha256)
    VALUES (N'ercot.V_LF_By_Model_Study_Area', 0x64AC78EA434693BB2D3D25C12463AD34AADE21BA95127A48ED41BEB479AA5B0C),
           (N'ercot.V_LF_By_Model_Weather_Zone', 0x40D769D2F1E9451E75EC504DCCF13C12EECB7386EAC81323BBE56AF7EE3D3481),
           (N'ercot.V_WPP_Hourly_Actual_Forecast_Geo', 0x6BD8DAB58DE9FFFC84A0489638C5B4FAC59271D060BBD231F0E34419F7CB966A),
           (N'ercot.V_SPP_Hourly_Actual_Forecast_Geo', 0x0FA1B629F851EDAA21D884B125499C6B359C5BE8E7204C83E91686BD1B7A7EDA),
           (N'ercot.V_Fuel_Mix', 0x0B27426C59B71712E38F028B69D21B5BA656E4743C4DFD54D8C565468F11363A),
           (N'vendor.v_ERCOT_DAM_Settlement_Point_Prices', 0x1B1D305B708041B769E1A224408C13082810A94AB70BE03A2A77ACAB8262F2E1),
           (N'vendor.v_ERCOT_DAM_Load_Zone_Hub_Prices', 0x90F1205AD710BA44E85A4D61245C42F85A423AEB23379BF5614DF48281492E9C),
           (N'vendor.v_ERCOT_RTM_Load_Zone_Hub_Prices', 0xBDB0AF177ED62E96DA046B154EAD5705804CC9331D30242B38DA46E667F68091),
           (N'vendor.v_ERCOT_DAM_Hourly_LMPs', 0x6504F23C9482A87646D37AB8FC35F2EF2F57E6B3AA95F40D084101F93FAB73DC),
           (N'vendor.v_ERCOT_LMPSROSNODENP', 0x3F886901594545C81EBEDFFB1BEEA0372AE3D667C679E66B8B9BC0D722CE0152);

-- Every object-level permission on the ten views, as it stands now (no hard-coded list: the
-- post-check proves only that this script removed none).
IF (OBJECT_ID(N'tempdb..#ErcotEh7RevertGrants') IS NOT NULL)
    BEGIN
        DROP TABLE #ErcotEh7RevertGrants;
    END

SELECT v.ViewName,
       p.minor_id AS MinorId,
       dp.name COLLATE DATABASE_DEFAULT AS PrincipalName,
       p.permission_name COLLATE DATABASE_DEFAULT AS PermissionName,
       p.state COLLATE DATABASE_DEFAULT AS PermissionState
    INTO #ErcotEh7RevertGrants
    FROM #ErcotEh7RevertViews AS v
        JOIN sys.database_permissions AS p
            ON p.class = 1
           AND p.major_id = OBJECT_ID(v.ViewName)
        JOIN sys.database_principals AS dp
            ON dp.principal_id = p.grantee_principal_id;

-- The merge steps live in another database; read through sp_executesql so a missing database or
-- permission is caught here, and refuse when it cannot be read.
BEGIN TRY
    EXEC sp_executesql
        N'SELECT @n = COUNT(*)
              FROM DataLoaderPlatform.core.AdditionalProcesses AS ap
              WHERE ap.ProcessText LIKE N''%merge[_]ercot%''
                AND ap.Enabled = 1;',
        N'@n INT OUTPUT',
        @n = @StepEnabled OUTPUT;
END TRY
BEGIN CATCH
    SET @StepEnabled = NULL;
END CATCH

SELECT @Bad = STRING_AGG(v.ViewName, N', ')
    FROM #ErcotEh7RevertViews AS v
        LEFT JOIN sys.sql_modules AS m
            ON m.object_id = OBJECT_ID(v.ViewName)
    WHERE m.object_id IS NULL
       OR (m.definition NOT LIKE N'%DLP_ERCOT_EH7%'
           AND HASHBYTES('SHA2_256', m.definition) <> v.RevertedSha256);

IF (@@TRANCOUNT > 0)
    BEGIN
        RAISERROR(N'EH7 revert refused: a transaction is already open in this session. Commit or roll it back, then re-run. Nothing changed.', 16, 1);
        SET NOEXEC ON;
    END
ELSE IF (@StepEnabled IS NULL)
    BEGIN
        RAISERROR(N'EH7 revert refused: could not read DataLoaderPlatform.core.AdditionalProcesses to confirm the ERCOT merge steps are disabled. Nothing changed.', 16, 1);
        SET NOEXEC ON;
    END
ELSE IF (@StepEnabled > 0)
    BEGIN
        RAISERROR(N'EH7 revert refused: %d core.AdditionalProcesses step(s) running DLP.merge_ercot* are enabled; the restored SCED view would hide every row they write. Disable them first (§9.7). Nothing changed.', 16, 1, @StepEnabled);
        SET NOEXEC ON;
    END
ELSE IF (@Bad IS NOT NULL)
    BEGIN
        RAISERROR(N'EH7 revert refused: missing, or neither EH7-patched nor already reverted (changed by someone else?): %s. Nothing changed.', 16, 1, @Bad);
        SET NOEXEC ON;
    END
ELSE
    BEGIN
        BEGIN TRANSACTION;
    END
GO

CREATE OR ALTER VIEW ercot.V_LF_By_Model_Study_Area
AS

SELECT Id,
       PostedDateTime,
       DeliveryDate,
       HourEnding,
       Valley,
       Model,
       DSTFlag
	FROM ercot.LF_By_Model_Study_Area
GO
IF (@@TRANCOUNT = 0)
    BEGIN
        RAISERROR(N'EH7 revert STOPPED: an error in the batch above rolled the transaction back, so nothing was changed. Fix the cause and re-run.', 16, 1);
        SET NOEXEC ON;
    END
GO

CREATE OR ALTER VIEW ercot.V_LF_By_Model_Weather_Zone
AS

SELECT Id,
       PostedDateTime,
       DeliveryDate,
       HourEnding,
       Coast,
       East,
       FarWest,
       North,
       NorthCentral,
       SouthCentral,
       Southern,
       West,
       SystemTotal,
       Model,
       InUseFlag,
       DSTFlag
	FROM ercot.LF_By_Model_Weather_Zone
GO
IF (@@TRANCOUNT = 0)
    BEGIN
        RAISERROR(N'EH7 revert STOPPED: an error in the batch above rolled the transaction back, so nothing was changed. Fix the cause and re-run.', 16, 1);
        SET NOEXEC ON;
    END
GO

CREATE OR ALTER VIEW ercot.V_WPP_Hourly_Actual_Forecast_Geo
AS

SELECT Id,
       PostedDateTime,
       DeliveryDate,
       HourEnding,
       GenSystemWide,
       COPHSLSystemWide,
       STWPFSystemWide,
       WGRPPSystemWide,
       GenPanhandle,
       COPHSLPanhandle,
       STWPFPanhandle,
       WGRPPPanhandle,
       GenCoastal,
       COPHSLCoastal,
       STWPFCoastal,
       WGRPPCoastal,
       GenSouth,
       COPHSLSouth,
       STWPFSouth,
       WGRPPSouth,
       GenWest,
       COPHSLWest,
       STWPFWest,
       WGRPPWest,
       GenNorth,
       COPHSLNorth,
       STWPFNorth,
       WGRPPNorth,
       HSLSystemWide,
       DSTFlag
	FROM ercot.WPP_Hourly_Actual_Forecast_Geo
GO
IF (@@TRANCOUNT = 0)
    BEGIN
        RAISERROR(N'EH7 revert STOPPED: an error in the batch above rolled the transaction back, so nothing was changed. Fix the cause and re-run.', 16, 1);
        SET NOEXEC ON;
    END
GO

CREATE OR ALTER VIEW ercot.V_SPP_Hourly_Actual_Forecast_Geo
AS

SELECT Id,
       PostedDateTime,
       DeliveryDate,
       HourEnding,
       GenSystemWide,
       COPHSLSystemWide,
       STPPFSystemWide,
       PVGRPPSystemWide,
       GenCenterWest,
       COPHSLCenterWest,
       STPPFCenterWest,
       PVGRPPCenterWest,
       GenNorthWest,
       COPHSLNorthWest,
       STPPFNorthWest,
       PVGRPPNorthWest,
       GenFarWest,
       COPHSLFarWest,
       STPPFFarWest,
       PVGRPPFarWest,
       GenFarEast,
       COPHSLFarEast,
       STPPFFarEast,
       PVGRPPFarEast,
       GenSouthEast,
       COPHSLSouthEast,
       STPPFSouthEast,
       PVGRPPSouthEast,
       GenCenterEast,
       COPHSLCenterEast,
       STPPFCenterEast,
       PVGRPPCenterEast,
       HSLSystemWide,
       DSTFlag
	FROM ercot.SPP_Hourly_Actual_Forecast_Geo
GO
IF (@@TRANCOUNT = 0)
    BEGIN
        RAISERROR(N'EH7 revert STOPPED: an error in the batch above rolled the transaction back, so nothing was changed. Fix the cause and re-run.', 16, 1);
        SET NOEXEC ON;
    END
GO
CREATE OR ALTER VIEW ercot.V_Fuel_Mix 
AS
SELECT Id,
       GenDateTime,
       CoalAndLignite,
       Hydro,
       NaturalGas,
       Nuclear,
       Other,
       PowerStorage,
       Solar,
       Wind
	FROM ercot.Fuel_Mix
GO
IF (@@TRANCOUNT = 0)
    BEGIN
        RAISERROR(N'EH7 revert STOPPED: an error in the batch above rolled the transaction back, so nothing was changed. Fix the cause and re-run.', 16, 1);
        SET NOEXEC ON;
    END
GO
CREATE OR ALTER VIEW vendor.v_ERCOT_DAM_Settlement_Point_Prices
AS
SELECT Id,
       ReportId,
       DeliveryDate,
       HourEnding,
       SettlementPoint,
       SettlementPointPrice,
       DSTFlag
	FROM vendor.ERCOT_DAM_Settlement_Point_Prices
GO
IF (@@TRANCOUNT = 0)
    BEGIN
        RAISERROR(N'EH7 revert STOPPED: an error in the batch above rolled the transaction back, so nothing was changed. Fix the cause and re-run.', 16, 1);
        SET NOEXEC ON;
    END
GO
CREATE OR ALTER VIEW vendor.v_ERCOT_DAM_Load_Zone_Hub_Prices
AS
SELECT Id,
       ReportId,
       DeliveryDate,
       HourEnding,
       RepeatedHourFlag,
       SettlementPoint,
       SettlementPointPrice
	FROM vendor.ERCOT_DAM_Load_Zone_Hub_Prices
GO
IF (@@TRANCOUNT = 0)
    BEGIN
        RAISERROR(N'EH7 revert STOPPED: an error in the batch above rolled the transaction back, so nothing was changed. Fix the cause and re-run.', 16, 1);
        SET NOEXEC ON;
    END
GO
CREATE OR ALTER VIEW vendor.v_ERCOT_RTM_Load_Zone_Hub_Prices
AS
SELECT Id,
       ReportId,
       DeliveryDate,
       DeliveryHour,
       DeliveryInterval,
       RepeatedHourFlag,
       SettlementPointName,
       SettlementPointType,
       SettlementPointPrice
	FROM vendor.ERCOT_RTM_Load_Zone_Hub_Prices
GO
IF (@@TRANCOUNT = 0)
    BEGIN
        RAISERROR(N'EH7 revert STOPPED: an error in the batch above rolled the transaction back, so nothing was changed. Fix the cause and re-run.', 16, 1);
        SET NOEXEC ON;
    END
GO

CREATE OR ALTER VIEW vendor.v_ERCOT_DAM_Hourly_LMPs
AS
SELECT Id,
       DeliveryDate,
       HourEnding,
       BusName,
       LMP,
       DSTFlag
	FROM vendor.ERCOT_DAM_Hourly_LMPs
GO
IF (@@TRANCOUNT = 0)
    BEGIN
        RAISERROR(N'EH7 revert STOPPED: an error in the batch above rolled the transaction back, so nothing was changed. Fix the cause and re-run.', 16, 1);
        SET NOEXEC ON;
    END
GO
CREATE OR ALTER VIEW vendor.v_ERCOT_LMPSROSNODENP
AS
SELECT E.Id,
       L.ReportDate,
       E.SCEDTimestamp,
       E.RepeatedHourFlag,
       E.SettlementPoint,
       E.LMP
	FROM vendor.ERCOT_LMPSROSNODENP E
		 JOIN vendor.ExcelParser_Info_Log L ON E.ReportId = L.Id
GO

-- -------------------------------------------------------------------------------------
-- Post-checks: every view holds exactly this revert's text, and every captured permission
-- survives; only then COMMIT.
-- -------------------------------------------------------------------------------------
DECLARE @Wrong      NVARCHAR(MAX),
        @GrantsGone NVARCHAR(MAX),
        @Msg        NVARCHAR(2048);

SELECT @Wrong = STRING_AGG(v.ViewName, N', ')
    FROM #ErcotEh7RevertViews AS v
        LEFT JOIN sys.sql_modules AS m
            ON m.object_id = OBJECT_ID(v.ViewName)
    WHERE m.object_id IS NULL
       OR HASHBYTES('SHA2_256', m.definition) <> v.RevertedSha256;

SELECT @GrantsGone = STRING_AGG(CONCAT(g.PrincipalName, N' ', g.PermissionName, N' on ', g.ViewName), N'; ')
    FROM #ErcotEh7RevertGrants AS g
    WHERE NOT EXISTS (
            SELECT 1
                FROM sys.database_permissions AS p
                    JOIN sys.database_principals AS dp
                        ON dp.principal_id = p.grantee_principal_id
                WHERE p.class = 1
                  AND p.major_id = OBJECT_ID(g.ViewName)
                  AND p.minor_id = g.MinorId
                  AND p.permission_name COLLATE DATABASE_DEFAULT = g.PermissionName
                  AND p.state COLLATE DATABASE_DEFAULT = g.PermissionState
                  AND dp.name COLLATE DATABASE_DEFAULT = g.PrincipalName
          );

IF (@@TRANCOUNT = 0)
    BEGIN
        THROW 51739, N'EH7 revert FAILED: an error above rolled the transaction back, so nothing was changed. Fix the cause and re-run.', 1;
    END
ELSE IF (@Wrong IS NOT NULL)
    BEGIN
        ROLLBACK TRANSACTION;
        SET @Msg = CONCAT(N'EH7 revert POST-CHECK FAILED, rolled back: stored text would differ from the capture for ', @Wrong, N'. Was this file re-saved by an editor that strips whitespace?');
        THROW 51739, @Msg, 1;
    END
ELSE IF (@GrantsGone IS NOT NULL)
    BEGIN
        ROLLBACK TRANSACTION;
        SET @Msg = CONCAT(N'EH7 revert GRANT POST-CHECK FAILED, rolled back: ', @GrantsGone, N'.');
        THROW 51729, @Msg, 1;
    END
ELSE
    BEGIN
        COMMIT TRANSACTION;
        PRINT N'EH7 revert: the ten views restored to the 2026-12-17 definitions (byte-identical apart from CREATE OR ALTER); every captured permission intact.';
    END
GO

-- End of the guarded section: always switch execution back on.
SET NOEXEC OFF;
GO
