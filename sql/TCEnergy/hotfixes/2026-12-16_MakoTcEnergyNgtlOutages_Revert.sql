USE [Mako];
GO

-- =====================================================================================
-- TCEnergy H3 REVERT - restores staging.usp_TC_Energy_NGTL_Outages_Process to its production
-- definition as captured read-only on 2026-12-16 (scratchpad\tcenergy-baseline\
-- staging.usp_TC_Energy_NGTL_Outages_Process.sql, from sys.sql_modules).
--
-- WHERE IT RUNS    ARMH-OPSDB01 / Mako. 🔒 PROD write: owner / DBA only.
-- ORDER (§10)      Only to undo H3's part 3 (the P8 patch). Not part of the forward runbook.
-- WHAT IT CHANGES  CREATE OR ALTER of the proc (permissions are kept). The body is verbatim from
--                  the capture, original layout; only "CREATE" became "CREATE OR ALTER".
--                  Token-identical to the capture; trailing whitespace and CRLF are not preserved.
-- WHAT IT DOES NOT CHANGE
--                  H3's schema changes and its L25-1 value correction stay (§9.8).
-- GUARD            ⚠ The restored proc divides FT-D and the heat value by 28.316846592 again
--                  (L25-1). Once H3 has corrected history (extended property DLP_L25_1_Corrected
--                  on the table), every re-read window row would go back to the wrong units next
--                  to corrected history. The first batch therefore refuses while that property
--                  exists, unless @AcceptMixedUnits is set to 1 below (a deliberate decision, e.g.
--                  together with a by-hand undo of the correction). It also refuses if the table or
--                  the proc is missing. A refusal raises an error and sets NOEXEC ON; the last
--                  batch sets NOEXEC OFF again.
-- RE-RUNNABLE      Yes.
-- =====================================================================================

-- ⚠ Set to 1 only after deciding to accept divided FT-D / heat values next to corrected history.
DECLARE @AcceptMixedUnits BIT = 0;

IF (OBJECT_ID(N'canada.TC_Energy_NGTL_Outages', N'U') IS NULL
    OR OBJECT_ID(N'staging.usp_TC_Energy_NGTL_Outages_Process', N'P') IS NULL)
    BEGIN
        RAISERROR(N'H3 revert refused: canada.TC_Energy_NGTL_Outages or staging.usp_TC_Energy_NGTL_Outages_Process is missing. Nothing changed.', 16, 1);
        SET NOEXEC ON;
    END
ELSE IF (@AcceptMixedUnits = 0
         AND EXISTS (
                SELECT 1
                    FROM sys.extended_properties AS ep
                    WHERE ep.class = 1
                      AND ep.major_id = OBJECT_ID(N'canada.TC_Energy_NGTL_Outages')
                      AND ep.minor_id = 0
                      AND ep.name = N'DLP_L25_1_Corrected'
            ))
    BEGIN
        RAISERROR(N'H3 revert refused: DLP_L25_1_Corrected is set - history holds FT-D in TJ/d and heat value in GJ/10^3m^3, and the restored proc would write divided values again. Undo the correction by hand first, or set @AcceptMixedUnits = 1. Nothing changed.', 16, 1);
        SET NOEXEC ON;
    END
GO
CREATE OR ALTER PROCEDURE [staging].[usp_TC_Energy_NGTL_Outages_Process]
AS
BEGIN
		
	SET NOCOUNT ON;
	SET XACT_ABORT ON;

	DECLARE @API_Log_Id INT = 0,
			@API_Id INT = 25,
			@ConversionRate FLOAT = 28.316846592

	WHILE EXISTS (SELECT TOP (1) 1 FROM vendor.API_Info_Log WHERE API_Id = @API_Id AND IsComplete = 1 AND IsProcessed = 0 AND Id > @API_Log_Id)
		BEGIN
			SELECT TOP (1) @API_Log_Id = Id
				FROM vendor.API_Info_Log 
				WHERE API_Id = @API_Id AND IsComplete = 1 AND IsProcessed = 0 AND Id > @API_Log_Id
				ORDER BY Id ASC						
			
			;WITH Src AS (
				SELECT RecordDate,
					   API_Log_Id,
					   TRY_CAST(NULLIF([Gas Day], '') AS DATE) GasDay,
					   TRY_CAST(NULLIF([USJR Actual Flow (10^3m^3/d)], '') AS FLOAT) / @ConversionRate USJRActualFlow,
					   TRY_CAST(NULLIF([USJR Base Capability (10^3m^3/d)], '') AS FLOAT) / @ConversionRate USJRBaseCapability,
					   TRY_CAST(NULLIF([USJR Outage Capability (10^3m^3/d)], '') AS FLOAT) / @ConversionRate USJROutageCapability,
					   TRY_CAST(NULLIF([USJR Impact (10^3m^3/d)], '') AS FLOAT) / @ConversionRate USJRImpact,
					   NULLIF([USJR Outage Description], '') USJROutageDescription,
					   TRY_CAST(NULLIF([USJR Assumed Heat Value (GJ/10^3m^3)], '') AS FLOAT) / @ConversionRate USJRAssumedHeatValue,
					   TRY_CAST(NULLIF([AB/BC FT-D (TJ/d)], '') AS FLOAT) / @ConversionRate ABBCFTD,
					   TRY_CAST(NULLIF([AB/BC Actual Flow (10^3m^3/d)], '') AS FLOAT) / @ConversionRate ABBCActualFlow,
					   TRY_CAST(NULLIF([AB/BC Base Capability (10^3m^3/d)], '') AS FLOAT) / @ConversionRate ABBCBaseCapability,
					   TRY_CAST(NULLIF([AB/BC Outage Capability (10^3m^3/d)], '') AS FLOAT) / @ConversionRate ABBCOutageCapability,
					   TRY_CAST(NULLIF([AB/BC Impact (10^3m^3/d)], '') AS FLOAT) / @ConversionRate ABBCImpact,
					   NULLIF([AB/BC Outage Description], '') ABBCOutageDescription,
					   TRY_CAST(NULLIF([AB/BC Assumed Heat Value (GJ/10^3m^3)], '') AS FLOAT) / @ConversionRate ABBCAssumedHeatValue,
					   TRY_CAST(NULLIF([EGAT FT-D (TJ/d)], '') AS FLOAT) / @ConversionRate EGATFTD,
					   TRY_CAST(NULLIF([EGAT Actual Flow (10^3m^3/d)], '') AS FLOAT) / @ConversionRate EGATActualFlow,
					   TRY_CAST(NULLIF([EGAT Base Capability (10^3m^3/d)], '') AS FLOAT) / @ConversionRate EGATBaseCapability,
					   TRY_CAST(NULLIF([EGAT Outage Capability (10^3m^3/d)], '') AS FLOAT) / @ConversionRate EGATOutageCapability,
					   TRY_CAST(NULLIF([EGAT Impact (10^3m^3/d)], '') AS FLOAT) / @ConversionRate EGATImpact,
					   NULLIF([EGAT Outage Description], '') EGATOutageDescription,
					   TRY_CAST(NULLIF([EGAT Assumed Heat Value (GJ/10^3m^3)], '') AS FLOAT) / @ConversionRate EGATAssumedHeatValue,
					   TRY_CAST(NULLIF([OSDA Actual Flow (10^3m^3/d)], '') AS FLOAT) / @ConversionRate OSDAActualFlow,
					   TRY_CAST(NULLIF([OSDA Base Capability (10^3m^3/d)], '') AS FLOAT) / @ConversionRate OSDABaseCapability,
					   TRY_CAST(NULLIF([OSDA Outage Capability (10^3m^3/d)], '') AS FLOAT) / @ConversionRate OSDAOutageCapability,
					   TRY_CAST(NULLIF([OSDA Impact (10^3m^3/d)], '') AS FLOAT) / @ConversionRate OSDAImpact,
					   NULLIF([OSDA Outage Description], '') OSDAOutageDescription,
					   TRY_CAST(NULLIF([OSDA Assumed Heat Value (GJ/10^3m^3)], '') AS FLOAT) / @ConversionRate OSDAAssumedHeatValue
					FROM staging.TC_Energy_NGTL_Outages
					WHERE	API_Log_Id = @API_Log_Id
			)

			MERGE INTO canada.TC_Energy_NGTL_Outages D
			USING Src S ON D.GasDay = S.GasDay
			WHEN NOT MATCHED THEN 
			INSERT 
				(RecordDate, API_Log_Id, GasDay, USJRActualFlow, USJRBaseCapability, USJROutageCapability, USJRImpact, USJROutageDescription, USJRAssumedHeatValue,
				ABBCFTD, ABBCActualFlow, ABBCBaseCapability, ABBCOutageCapability, ABBCImpact, ABBCOutageDescription, ABBCAssumedHeatValue, EGATFTD, EGATActualFlow,
				EGATBaseCapability, EGATOutageCapability, EGATImpact, EGATOutageDescription, EGATAssumedHeatValue, OSDAActualFlow, OSDABaseCapability, OSDAOutageCapability,
				OSDAImpact, OSDAOutageDescription, OSDAAssumedHeatValue)
			VALUES
				(S.RecordDate, S.API_Log_Id, S.GasDay, S.USJRActualFlow, S.USJRBaseCapability, S.USJROutageCapability, S.USJRImpact, S.USJROutageDescription, S.USJRAssumedHeatValue,
				S.ABBCFTD, S.ABBCActualFlow, S.ABBCBaseCapability, S.ABBCOutageCapability, S.ABBCImpact, S.ABBCOutageDescription, S.ABBCAssumedHeatValue, S.EGATFTD, S.EGATActualFlow,
				S.EGATBaseCapability, S.EGATOutageCapability, S.EGATImpact, S.EGATOutageDescription, S.EGATAssumedHeatValue, S.OSDAActualFlow, S.OSDABaseCapability, S.OSDAOutageCapability,
				S.OSDAImpact, S.OSDAOutageDescription, S.OSDAAssumedHeatValue)
			WHEN MATCHED AND
				(ISNULL(D.USJRActualFlow, -1) <> ISNULL(S.USJRActualFlow, -1)) OR
				(ISNULL(D.USJRBaseCapability, -1) <> ISNULL(S.USJRBaseCapability, -1)) OR 
				(ISNULL(D.USJROutageCapability, -1) <> ISNULL(S.USJROutageCapability, -1)) OR 
				(ISNULL(D.USJRImpact, -1) <> ISNULL(S.USJRImpact, -1)) OR 
				(ISNULL(D.USJROutageDescription, '') <> ISNULL(S.USJROutageDescription, '')) OR  
				(ISNULL(D.USJRAssumedHeatValue, -1) <> ISNULL(S.USJRAssumedHeatValue, -1)) OR
				(ISNULL(D.ABBCFTD, -1) <> ISNULL(S.ABBCFTD, -1)) OR 
				(ISNULL(D.ABBCActualFlow, -1) <> ISNULL(S.ABBCActualFlow, -1)) OR 
				(ISNULL(D.ABBCBaseCapability, -1) <> ISNULL(S.ABBCBaseCapability, -1)) OR 
				(ISNULL(D.ABBCOutageCapability, -1) <> ISNULL(S.ABBCOutageCapability, -1)) OR 
				(ISNULL(D.ABBCImpact, -1) <> ISNULL(S.ABBCImpact, -1)) OR 
				(ISNULL(D.ABBCOutageDescription, '') <> ISNULL(S.ABBCOutageDescription, '')) OR  
				(ISNULL(D.ABBCAssumedHeatValue, -1) <> ISNULL(S.ABBCAssumedHeatValue, -1)) OR 
				(ISNULL(D.EGATFTD, -1) <> ISNULL(S.EGATFTD, -1)) OR 
				(ISNULL(D.EGATActualFlow, -1) <> ISNULL(S.EGATActualFlow, -1)) OR
				(ISNULL(D.EGATBaseCapability, -1) <> ISNULL(S.EGATBaseCapability, -1)) OR 
				(ISNULL(D.EGATOutageCapability, -1) <> ISNULL(S.EGATOutageCapability, -1)) OR 
				(ISNULL(D.EGATImpact, -1) <> ISNULL(S.EGATImpact, -1)) OR 
				(ISNULL(D.EGATOutageDescription, '') <> ISNULL(S.EGATOutageDescription, '')) OR  
				(ISNULL(D.EGATAssumedHeatValue, -1) <> ISNULL(S.EGATAssumedHeatValue, -1)) OR 
				(ISNULL(D.OSDAActualFlow, -1) <> ISNULL(S.OSDAActualFlow, -1)) OR 
				(ISNULL(D.OSDABaseCapability, -1) <> ISNULL(S.OSDABaseCapability, -1)) OR 
				(ISNULL(D.OSDAOutageCapability, -1) <> ISNULL(S.OSDAOutageCapability, -1)) OR
				(ISNULL(D.OSDAImpact, -1) <> ISNULL(S.OSDAImpact, -1)) OR 
				(ISNULL(D.OSDAOutageDescription, '') <> ISNULL(S.OSDAOutageDescription, '')) OR  
				(ISNULL(D.OSDAAssumedHeatValue, -1) <> ISNULL(S.OSDAAssumedHeatValue, -1))
			THEN UPDATE SET
				RecordDate = S.RecordDate, 
				API_Log_Id = S.API_Log_Id, 
				USJRActualFlow = S.USJRActualFlow, 
				USJRBaseCapability = S.USJRBaseCapability, 
				USJROutageCapability = S.USJROutageCapability, 
				USJRImpact = S.USJRImpact, 
				USJROutageDescription = S.USJROutageDescription, 
				USJRAssumedHeatValue = S.USJRAssumedHeatValue,
				ABBCFTD = S.ABBCFTD, 
				ABBCActualFlow = S.ABBCActualFlow, 
				ABBCBaseCapability = S.ABBCBaseCapability, 
				ABBCOutageCapability = S.ABBCOutageCapability, 
				ABBCImpact = S.ABBCImpact, 
				ABBCOutageDescription = S.ABBCOutageDescription, 
				ABBCAssumedHeatValue = S.ABBCAssumedHeatValue, 
				EGATFTD = S.EGATFTD, 
				EGATActualFlow = S.EGATActualFlow,
				EGATBaseCapability = S.EGATBaseCapability, 
				EGATOutageCapability = S.EGATOutageCapability, 
				EGATImpact = S.EGATImpact, 
				EGATOutageDescription = S.EGATOutageDescription, 
				EGATAssumedHeatValue = S.EGATAssumedHeatValue, 
				OSDAActualFlow = S.OSDAActualFlow, 
				OSDABaseCapability = S.OSDABaseCapability, 
				OSDAOutageCapability = S.OSDAOutageCapability,
				OSDAImpact = S.OSDAImpact, 
				OSDAOutageDescription = S.OSDAOutageDescription, 
				OSDAAssumedHeatValue = S.OSDAAssumedHeatValue;
				

			UPDATE vendor.API_Info_Log
				SET IsProcessed = 1
				WHERE Id = @API_Log_Id

		END					

	-- Clean up. Delete "Raw" data that iss over a month old
	DELETE R
		FROM staging.TC_Energy_NGTL_Outages R
				JOIN vendor.API_Info_Log A ON R.API_Log_Id = A.Id
		WHERE (A.IsProcessed = 1 AND R.RecordDate < DATEADD(WEEK, -1, GETDATE())) OR R.RecordDate < DATEADD(MONTH, -1, GETDATE())
	
END
GO

-- -------------------------------------------------------------------------------------
-- Grant post-check (uniform across the TCEnergy hotfixes, §9.7).
-- -------------------------------------------------------------------------------------
DECLARE @MissingGrants NVARCHAR(1000),
        @Msg           NVARCHAR(2048);

SELECT @MissingGrants = STRING_AGG(CONCAT(g.PrincipalName, N' SELECT on ', g.ObjectName), N'; ')
    FROM (
        VALUES (N'ARM\svc_WCSBDshBrd-Dev', N'canada.NGTL_GP_MMCF'),
               (N'ARM\svc_WCSBDshBrd-Prd', N'canada.NGTL_GP_MMCF'),
               (N'ARM\svc_WCSBDshBrd-Dev', N'canada.V_TC_Energy_NGTL_Outages'),
               (N'ARM\svc_WCSBDshBrd-Prd', N'canada.V_TC_Energy_NGTL_Outages')
    ) AS g (PrincipalName, ObjectName)
    WHERE NOT EXISTS (
            SELECT 1
                FROM sys.database_permissions AS p
                    JOIN sys.database_principals AS dp
                        ON dp.principal_id = p.grantee_principal_id
                WHERE p.class = 1
                  AND p.major_id = OBJECT_ID(g.ObjectName)
                  AND p.minor_id = 0
                  AND p.permission_name = N'SELECT'
                  AND p.state IN ('G', 'W')
                  AND dp.name COLLATE DATABASE_DEFAULT = g.PrincipalName
          );

IF (@MissingGrants IS NOT NULL)
    BEGIN
        SET @Msg = CONCAT(N'H3 revert GRANT POST-CHECK FAILED: ', @MissingGrants, N'. Restore the grants; the WCSB dashboard is cut off.');
        THROW 51729, @Msg, 1;
    END
ELSE
    BEGIN
        PRINT N'H3 revert: staging.usp_TC_Energy_NGTL_Outages_Process restored; WCSB dashboard grants intact.';
    END
GO

-- End of the guarded section: always switch execution back on.
SET NOEXEC OFF;
GO
