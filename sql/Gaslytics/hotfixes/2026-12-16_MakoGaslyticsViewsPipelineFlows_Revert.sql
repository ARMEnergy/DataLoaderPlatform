USE [Mako];
GO

-- =====================================================================================
-- Gaslytics H4b REVERT - restores vendor.v_Gaslytics_Pipeline_Flows and
-- vendor.v_Gaslytics_Pipeline_Flows_V2 to their production definitions as captured
-- read-only on 2026-12-16 (scratchpad\gaslytics-baseline\*.sql, from sys.sql_modules).
--
-- WHERE IT RUNS    ARMH-OPSDB01 / Mako. 🔒 PROD write: owner only.
-- WHAT IT CHANGES  CREATE OR ALTER of the two views (permissions are kept). Bodies verbatim
--                  from the capture, original layout; only "CREATE" became "CREATE OR ALTER".
-- ⚠ EFFECT         The V2 view reads vendor.Gaslytics_Pipeline_Flows_V2 again - a table that
--                  froze at the switch (and that DropOldTables removes; do not revert after
--                  it has run). The V1 view shows V1's future flow days again.
-- RE-RUNNABLE      Yes.
-- =====================================================================================

CREATE OR ALTER VIEW vendor.v_Gaslytics_Pipeline_Flows
AS
SELECT Id,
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
       pipelineOperatorName,
       pipelineName,
       pointName,
       meterTypePrimary,
       meterTypeSecondary,
       locationTypeCode,
       locationDescription,
       flowDirection,
       flowDirectionCode,
       zone,
       connectingParty,
       locProp,
       pointIsActive,
       domain,
       region,
       subregion,
       state,
       county,
       producingArea,
       latitude,
       longitude,
       designCapacity,
       uom,
       operationalCapacity,
       scheduledVolume,
       utilization,
       bestAvailable
	FROM vendor.Gaslytics_Pipeline_Flows (NOLOCK)
GO

CREATE OR ALTER VIEW vendor.v_Gaslytics_Pipeline_Flows_V2
AS
SELECT Id,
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
       pipelineOperatorName,
       pipelineName,
       pointName,
       meterTypePrimary,
       meterTypeSecondary,
       locationTypeCode,
       locationDescription,
       flowDirection,
       flowDirectionCode,
       zone,
       connectingParty,
       locProp,
       pointIsActive,
       domain,
       region,
       subregion,
       state,
       county,
       producingArea,
       latitude,
       longitude,
       designCapacity,
       uom,
       operationalCapacity,
       scheduledVolume,
       utilization,
       bestAvailable
	FROM vendor.Gaslytics_Pipeline_Flows_V2 (NOLOCK)
GO
