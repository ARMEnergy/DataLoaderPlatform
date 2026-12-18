USE [Mako];
GO

-- =====================================================================================
-- Gaslytics H2b REVERT - restores staging.usp_API_Gaslytics_Pipeline_Flows_Process_V2 to
-- its production definition as captured read-only on 2026-12-16
-- (scratchpad\gaslytics-baseline\staging.usp_API_Gaslytics_Pipeline_Flows_Process_V2.sql).
--
-- WHERE IT RUNS    ARMH-OPSDB01 / Mako. 🔒 PROD write: owner only.
-- WHAT IT CHANGES  CREATE OR ALTER of that one proc (permissions are kept). Body verbatim
--                  from the capture, original layout, including its trailing commented notes;
--                  only "CREATE" became "CREATE OR ALTER".
-- WHEN             Only if the swap itself is undone, i.e. V2 is to be the legacy target
--                  again. ⚠ The restored proc MERGEs into vendor.Gaslytics_Pipeline_Flows_V2,
--                  which froze at the switch and which no view reads after H4b; with the swap
--                  in place, a rollback (§8.7) should keep H2b's patched proc instead.
--                  Undoing the renames is not planned (§8.7) and is not done here.
-- RE-RUNNABLE      Yes.
-- =====================================================================================

CREATE OR ALTER PROCEDURE staging.usp_API_Gaslytics_Pipeline_Flows_Process_V2
AS
BEGIN

	--RETURN;

	SET NOCOUNT ON;
	SET XACT_ABORT ON;

	DECLARE @API_Log_Id INT = 0,
			@API_Id INT = 65

	WHILE EXISTS (SELECT TOP (1) 1 FROM vendor.API_Info_Log WHERE API_Id = @API_Id AND IsComplete = 1 AND IsProcessed = 0 AND Id > @API_Log_Id)
		BEGIN
			SELECT TOP (1) @API_Log_Id = Id
				FROM vendor.API_Info_Log
				WHERE API_Id = @API_Id AND IsComplete = 1 AND IsProcessed = 0 AND Id > @API_Log_Id
				ORDER BY Id ASC

			DROP TABLE IF EXISTS #Gaslytics_Pipeline_Flows
			CREATE TABLE #Gaslytics_Pipeline_Flows
			(
				Id INT IDENTITY(1, 1),
				RecordDate DATETIME NOT NULL,
				API_Log_Id INT NOT NULL,
				flowDate DATE,
				lastModifiedDate NVARCHAR(150),
				dateFrequency NVARCHAR(150) NOT NULL,
				dateFrequencyDesc NVARCHAR(150),
				nominationCycle NVARCHAR(150) NOT NULL,
				legacyPointLogicPointId NVARCHAR(150),
				legacyPointLogicLciId NVARCHAR(150),
				legacyBentekPointId NVARCHAR(150),
				componentPointId NVARCHAR(150) NOT NULL,
				componentCreateDate NVARCHAR(150),
				pipelineOperatorId NVARCHAR(150),
				pipelineOperatorName NVARCHAR(150),
				pipelineId NVARCHAR(150),
				pipelineName NVARCHAR(150),
				pointName NVARCHAR(150),
				meterTypePrimary NVARCHAR(150),
				meterTypeIdPrimary NVARCHAR(150),
				meterTypeIdSecondary NVARCHAR(150),
				meterTypeSecondary NVARCHAR(150),
				locationTypeCode NVARCHAR(150) NOT NULL,
				locationDescription NVARCHAR(150),
				locationTypeId NVARCHAR(150),
				flowDirection NVARCHAR(150),
				flowDirectionCode NVARCHAR(150),
				flowDirectionId NVARCHAR(150),
				zone NVARCHAR(150),
				companyId NVARCHAR(150),
				connectingParty NVARCHAR(150),
				locProp NVARCHAR(150),
				pointIsActive NVARCHAR(150),
				domain NVARCHAR(150),
				domainId NVARCHAR(150),
				regionId NVARCHAR(150),
				region NVARCHAR(150),
				subregionId NVARCHAR(150),
				subregion NVARCHAR(150),
				stateId NVARCHAR(150),
				state NVARCHAR(150),
				countyId NVARCHAR(150),
				county NVARCHAR(150),
				producingArea NVARCHAR(150),
				producingAreaId NVARCHAR(150),
				latitude NVARCHAR(150),
				longitude NVARCHAR(150),
				designCapacity NVARCHAR(150),
				uom NVARCHAR(150),
				operationalCapacity NVARCHAR(150),
				scheduledVolume NVARCHAR(150),
				utilization NVARCHAR(150),
				bestAvailable NVARCHAR(150),
				RN INT,
				PRIMARY KEY (flowDate, dateFrequency, nominationCycle, componentPointId, locationTypeCode, Id)

			)


			INSERT INTO #Gaslytics_Pipeline_Flows
			(
			    RecordDate,
			    API_Log_Id,
			    flowDate,
			    lastModifiedDate,
			    dateFrequency,
			    dateFrequencyDesc,
			    nominationCycle,
			    legacyPointLogicPointId,
			    legacyPointLogicLciId,
			    legacyBentekPointId,
			    componentPointId,
			    componentCreateDate,
			    pipelineOperatorId,
			    pipelineOperatorName,
			    pipelineId,
			    pipelineName,
			    pointName,
			    meterTypePrimary,
			    meterTypeIdPrimary,
			    meterTypeIdSecondary,
			    meterTypeSecondary,
			    locationTypeCode,
			    locationDescription,
			    locationTypeId,
			    flowDirection,
			    flowDirectionCode,
			    flowDirectionId,
			    zone,
			    companyId,
			    connectingParty,
			    locProp,
			    pointIsActive,
			    domain,
			    domainId,
			    regionId,
			    region,
			    subregionId,
			    subregion,
			    stateId,
			    state,
			    countyId,
			    county,
			    producingArea,
			    producingAreaId,
			    latitude,
			    longitude,
			    designCapacity,
			    uom,
			    operationalCapacity,
			    scheduledVolume,
			    utilization,
			    bestAvailable,
				RN
			)

			SELECT	RecordDate,
			    API_Log_Id,
			    CAST(flowDate AS DATE) flowDate,
			    lastModifiedDate,
			    dateFrequency,
			    dateFrequencyDesc,
			    nominationCycle,
			    legacyPointLogicPointId,
			    legacyPointLogicLciId,
			    legacyBentekPointId,
			    componentPointId,
			    componentCreateDate,
			    pipelineOperatorId,
			    pipelineOperatorName,
			    pipelineId,
			    pipelineName,
			    pointName,
			    meterTypePrimary,
			    meterTypeIdPrimary,
			    meterTypeIdSecondary,
			    meterTypeSecondary,
			    locationTypeCode,
			    locationDescription,
			    locationTypeId,
			    flowDirection,
			    flowDirectionCode,
			    flowDirectionId,
			    zone,
			    companyId,
			    connectingParty,
			    locProp,
			    pointIsActive,
			    domain,
			    domainId,
			    regionId,
			    region,
			    subregionId,
			    subregion,
			    stateId,
			    state,
			    countyId,
			    county,
			    producingArea,
			    producingAreaId,
			    latitude,
			    longitude,
			    designCapacity,
			    uom,
			    operationalCapacity,
			    scheduledVolume,
			    utilization,
			    bestAvailable,
				ROW_NUMBER() OVER (PARTITION BY flowDate, dateFrequency, nominationCycle, componentPointId, locationTypeCode ORDER BY Id DESC) RN
				FROM staging.API_Gaslytics_Pipeline_Flows
				WHERE	API_Log_Id = @API_Log_Id

			DELETE FROM #Gaslytics_Pipeline_Flows
				WHERE RN > 1

			-- Created by GitHub Copilot in SSMS - review carefully before executing
			MERGE INTO vendor.Gaslytics_Pipeline_Flows_V2 WITH (HOLDLOCK) AS tgt
			USING #Gaslytics_Pipeline_Flows AS src
				ON  tgt.flowDate         = src.flowDate
				AND tgt.dateFrequency    = src.dateFrequency
				AND tgt.nominationCycle  = src.nominationCycle
				AND tgt.componentPointId = src.componentPointId
				AND tgt.locationTypeCode = src.locationTypeCode
			WHEN MATCHED THEN
				UPDATE SET
					tgt.RecordDate              = src.RecordDate,
					tgt.API_Log_Id              = src.API_Log_Id,
					tgt.lastModifiedDate        = src.lastModifiedDate,
					tgt.dateFrequencyDesc       = src.dateFrequencyDesc,
					tgt.legacyPointLogicPointId = src.legacyPointLogicPointId,
					tgt.legacyPointLogicLciId   = src.legacyPointLogicLciId,
					tgt.legacyBentekPointId     = src.legacyBentekPointId,
					tgt.componentCreateDate     = src.componentCreateDate,
					tgt.pipelineOperatorId      = src.pipelineOperatorId,
					tgt.pipelineOperatorName    = src.pipelineOperatorName,
					tgt.pipelineId              = src.pipelineId,
					tgt.pipelineName            = src.pipelineName,
					tgt.pointName               = src.pointName,
					tgt.meterTypePrimary        = src.meterTypePrimary,
					tgt.meterTypeIdPrimary      = src.meterTypeIdPrimary,
					tgt.meterTypeIdSecondary    = src.meterTypeIdSecondary,
					tgt.meterTypeSecondary      = src.meterTypeSecondary,
					tgt.LocationDescription    = src.LocationDescription,
					tgt.locationTypeId          = src.locationTypeId,
					tgt.flowDirection           = src.flowDirection,
					tgt.flowDirectionCode       = src.flowDirectionCode,
					tgt.flowDirectionId         = src.flowDirectionId,
					tgt.zone                    = src.zone,
					tgt.companyId               = src.companyId,
					tgt.connectingParty         = src.connectingParty,
					tgt.locProp                 = src.locProp,
					tgt.pointIsActive           = src.pointIsActive,
					tgt.domain                  = src.domain,
					tgt.domainId                = src.domainId,
					tgt.regionId                = src.regionId,
					tgt.region                  = src.region,
					tgt.subregionId             = src.subregionId,
					tgt.subregion               = src.subregion,
					tgt.stateId                 = src.stateId,
					tgt.state                   = src.state,
					tgt.countyId                = src.countyId,
					tgt.county                  = src.county,
					tgt.producingArea           = src.producingArea,
					tgt.producingAreaId         = src.producingAreaId,
					tgt.latitude                = src.latitude,
					tgt.longitude               = src.longitude,
					tgt.designCapacity          = src.designCapacity,
					tgt.uom                     = src.uom,
					tgt.operationalCapacity     = src.operationalCapacity,
					tgt.scheduledVolume         = src.scheduledVolume,
					tgt.utilization             = src.utilization,
					tgt.bestAvailable           = src.bestAvailable
			WHEN NOT MATCHED BY TARGET THEN
				INSERT (
					RecordDate, API_Log_Id, flowDate, lastModifiedDate, dateFrequency, dateFrequencyDesc,
					nominationCycle, legacyPointLogicPointId, legacyPointLogicLciId, legacyBentekPointId,
					componentPointId, componentCreateDate, pipelineOperatorId, pipelineOperatorName,
					pipelineId, pipelineName, pointName, meterTypePrimary, meterTypeIdPrimary,
					meterTypeIdSecondary, meterTypeSecondary, locationTypeCode, LocationDescription,
					locationTypeId, flowDirection, flowDirectionCode, flowDirectionId, zone, companyId,
					connectingParty, locProp, pointIsActive, domain, domainId, regionId, region,
					subregionId, subregion, stateId, state, countyId, county, producingArea,
					producingAreaId, latitude, longitude, designCapacity, uom, operationalCapacity,
					scheduledVolume, utilization, bestAvailable
				)
				VALUES (
					src.RecordDate, src.API_Log_Id, src.flowDate, src.lastModifiedDate, src.dateFrequency, src.dateFrequencyDesc,
					src.nominationCycle, src.legacyPointLogicPointId, src.legacyPointLogicLciId, src.legacyBentekPointId,
					src.componentPointId, src.componentCreateDate, src.pipelineOperatorId, src.pipelineOperatorName,
					src.pipelineId, src.pipelineName, src.pointName, src.meterTypePrimary, src.meterTypeIdPrimary,
					src.meterTypeIdSecondary, src.meterTypeSecondary, src.locationTypeCode, src.LocationDescription,
					src.locationTypeId, src.flowDirection, src.flowDirectionCode, src.flowDirectionId, src.zone, src.companyId,
					src.connectingParty, src.locProp, src.pointIsActive, src.domain, src.domainId, src.regionId, src.region,
					src.subregionId, src.subregion, src.stateId, src.state, src.countyId, src.county, src.producingArea,
					src.producingAreaId, src.latitude, src.longitude, src.designCapacity, src.uom, src.operationalCapacity,
					src.scheduledVolume, src.utilization, src.bestAvailable
				);


			UPDATE vendor.API_Info_Log
				SET IsProcessed = 1
				WHERE Id = @API_Log_Id

		END

	-- Clean up. Delete "Raw" data that iss over a month old
	DELETE R
		FROM staging.API_Gaslytics_Pipeline_Flows R
				JOIN vendor.API_Info_Log A ON R.API_Log_Id = A.Id
		WHERE (A.IsProcessed = 1 AND R.RecordDate < DATEADD(WEEK, -1, GETDATE())) OR R.RecordDate < DATEADD(MONTH, -1, GETDATE())

END



--DROP TABLE vendor.Gaslytics_Pipeline_Flows
--CREATE TABLE vendor.Gaslytics_Pipeline_Flows
--(
--Id int NOT NULL IDENTITY(1, 1),
--RecordDate datetime NOT NULL ,
--API_Log_Id int NOT NULL,
--flowDate DATE NOT NULL ,
--lastModifiedDate DATETIME ,
--dateFrequency nvarchar (150) ,
--dateFrequencyDesc nvarchar (150) ,
--nominationCycle nvarchar (150) ,
--legacyPointLogicPointId INT ,
--legacyPointLogicLciId nvarchar (150) ,
--legacyBentekPointId INT ,
--componentPointId INT ,
--componentCreateDate DATETIME,
--pipelineOperatorId nvarchar (150) ,
--pipelineOperatorName nvarchar (150) ,
--pipelineId INT ,
--pipelineName nvarchar (150) ,
--pointName nvarchar (150) ,
--meterTypePrimary nvarchar (150) ,
--meterTypeIdPrimary INT ,
--meterTypeIdSecondary INT ,
--meterTypeSecondary nvarchar (150) ,
--locationTypeCode nvarchar (150) ,
--locationDescription nvarchar (150) ,
--locationTypeId INT,
--flowDirection nvarchar (150) ,
--flowDirectionCode nvarchar (150) ,
--flowDirectionId INT ,
--zone nvarchar (150) ,
--companyId INT ,
--connectingParty nvarchar (150) ,
--locProp INT ,
--pointIsActive nvarchar (150) ,
--domain nvarchar (150) ,
--domainId INT ,
--regionId INT ,
--region nvarchar (150) ,
--subregionId INT ,
--subregion nvarchar (150) ,
--stateId INT,
--state nvarchar (150) ,
--countyId INT ,
--county nvarchar (150) ,
--producingArea nvarchar (150) ,
--producingAreaId INT,
--latitude FLOAT,
--longitude FLOAT ,
--designCapacity FLOAT,
--uom nvarchar (150) ,
--operationalCapacity FLOAT,
--scheduledVolume FLOAT ,
--utilization FLOAT ,
--bestAvailable BIT
--) ON [PRIMARY]
--GO
--ALTER TABLE vendor.Gaslytics_Pipeline_Flows ADD CONSTRAINT PK_Gaslytics_Pipeline_Flows PRIMARY KEY CLUSTERED (flowDate, Id) ON [PRIMARY]
--GO
GO
