USE [Mako];
GO

-- =====================================================================================
-- TCEnergy H7 / H7b REVERT - restores vendor.v_TC_Energy_Gas_Day_Summary, canada.V_NGTL_GP_MMCF,
-- canada.V_TC_Energy_NGTL_Transport and canada.V_TC_Energy_NGTL_Outages to their production
-- definitions as captured read-only on 2026-12-16 (scratchpad\tcenergy-baseline-exact\<schema>.<view>.sql,
-- from sys.sql_modules).
--
-- WHERE IT RUNS    ARMH-OPSDB01 / Mako. 🔒 PROD write: owner / DBA only.
-- ORDER (§10)      Only to undo H7 and H7b. Not part of the forward runbook.
-- WHAT IT CHANGES  CREATE OR ALTER of the four views (permissions are kept - the WCSB dashboard's
--                  grant on canada.V_TC_Energy_NGTL_Outages included; checked at the end). The
--                  bodies are verbatim from the capture, original layout including the blank line
--                  stored ahead of the Outages view's CREATE; only "CREATE" became "CREATE OR ALTER".
--                  Byte-identical to the capture (verified 2026-12-16; line endings follow git).
-- ⚠ WHEN           The reverted #16 and #23 views INNER JOIN vendor.API_Info_Log, so they HIDE every
--                  row the merges wrote (API_Log_Id NULL) and every row of an as-of the legacy never
--                  logged. Revert only before the switch, or together with a full rollback (§9.8).
--                  The reverted #16 view also shows old-convention gas days un-normalised, and the
--                  #23 view shows published signs (as before H7b). The reverted Transport view drops
--                  the 13 appended columns (they stay in the table).
-- GUARD            Pre-check: refuses (RAISERROR + NOEXEC) if the WCSB grants are already missing.
-- RE-RUNNABLE      Yes.
-- Each view batch below is exactly the captured definition (only CREATE -> CREATE OR ALTER);
-- this header is its own batch so that no comment is stored in a definition.
-- =====================================================================================
GO
-- Pre-check (review 2026-12-16): refuse to start if the WCSB dashboard grants are ALREADY
-- missing, so the post-check at the end can only report what this script changed. On
-- refusal NOEXEC is set: the view batches below compile but do not run.
DECLARE @MissingGrantsPre NVARCHAR(2000);

SELECT @MissingGrantsPre = STRING_AGG(CONCAT(g.PrincipalName, N' SELECT on ', g.ObjectName), N'; ')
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

IF (@MissingGrantsPre IS NOT NULL)
    BEGIN
        RAISERROR(N'H7 revert refused: the WCSB dashboard grants are ALREADY missing (%s). Restore them first. Nothing changed.', 16, 1, @MissingGrantsPre);
        SET NOEXEC ON;
    END
GO
CREATE OR ALTER VIEW vendor.v_TC_Energy_Gas_Day_Summary
AS

SELECT T.Id,
       TRY_CAST(L.API_Param AS DATE) ReportDate,
       T.[Group],
       T.Category,
       T.Value
	FROM vendor.TC_Energy_Gas_Day_Summary T
		 JOIN vendor.API_Info_Log L ON T.API_Log_Id = L.Id
GO
CREATE OR ALTER VIEW canada.V_NGTL_GP_MMCF
AS
SELECT N.Id,       
       CASE 
			WHEN L.API_Param LIKE '% %' THEN TRY_CAST(LEFT(L.API_Param, CHARINDEX(' ', L.API_Param)) AS DATE) 
			ELSE TRY_CAST(L.API_Param AS DATE)
		END ReportDate,
       N.VolumeSummary,
       N.ProratedNOM,
       N.ExtrapolatedVOL,
       N.[800NOM]
	FROM canada.NGTL_GP_MMCF N
		 JOIN vendor.API_Info_Log L ON N.API_Log_Id = L.Id
GO
CREATE OR ALTER VIEW canada.V_TC_Energy_NGTL_Transport
AS
SELECT Id,
       ScheduledDate,
       EgatCGD,
       EgatCGDFT,
       EgatCGDIT,
       EgatNGD,
       FoothillsSkCGD,
       FoothillsSkCGDFT,
       FoothillsSkCGDIT,
       FoothillsSkNGD,
       WgatCGD,
       WgatCGDFT,
       WgatCGDIT,
       WgatNGD,
       FoothillsBcCGD,
       FoothillsBcCGDFT,
       FoothillsBcCGDIT,
       FoothillsBcNGD,
       NedaCGD,
       NedaCGDFT,
       NedaCGDIT,
       NedaNGD,
       UsjrCGD,
       UsjrCGDFT,
       UsjrCGDIT,
       UsjrNGD
	FROM canada.TC_Energy_NGTL_E6M3
GO

CREATE OR ALTER VIEW [canada].[V_TC_Energy_NGTL_Outages]
AS
SELECT Id,
       GasDay,
       USJRActualFlow,
       USJRBaseCapability,
       USJROutageCapability,
       USJRImpact,
       USJROutageDescription,
       USJRAssumedHeatValue,
       ABBCFTD,
       ABBCActualFlow,
       ABBCBaseCapability,
       ABBCOutageCapability,
       ABBCImpact,
       ABBCOutageDescription,
       ABBCAssumedHeatValue,
       EGATFTD,
       EGATActualFlow,
       EGATBaseCapability,
       EGATOutageCapability,
       EGATImpact,
       EGATOutageDescription,
       EGATAssumedHeatValue,
       OSDAActualFlow,
       OSDABaseCapability,
       OSDAOutageCapability,
       OSDAImpact,
       OSDAOutageDescription,
       OSDAAssumedHeatValue
	FROM canada.TC_Energy_NGTL_Outages
GO

-- -------------------------------------------------------------------------------------
-- Grant post-check (§9.7): the Outages view carries the WCSB dashboard's grant.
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
        SET @Msg = CONCAT(N'H7 revert GRANT POST-CHECK FAILED: ', @MissingGrants, N'. Restore the grants; the WCSB dashboard is cut off.');
        THROW 51729, @Msg, 1;
    END
ELSE
    BEGIN
        PRINT N'H7 revert: the four views restored to the 2026-12-16 definitions; WCSB dashboard grants intact.';
    END
GO

-- End of the guarded section: always switch execution back on.
SET NOEXEC OFF;
GO
