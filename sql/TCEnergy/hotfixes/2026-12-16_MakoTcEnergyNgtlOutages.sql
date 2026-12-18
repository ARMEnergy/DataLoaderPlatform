USE [Mako];
GO

-- =====================================================================================
-- TCEnergy H3 - Mako: canada.TC_Energy_NGTL_Outages (legacy #25)          ⚠ CHANGES VALUES
-- (design §9.7 H3, P7, P8; facts §13a items 1, 8, 9)
--
-- WHERE IT RUNS    ARMH-OPSDB01 / Mako. 🔒 PROD write: owner / DBA only. Run 13:00-16:00 Central,
--                  away from the legacy #25 tick (05:07 Central, once a day).
-- ORDER (§10)      Step 6: H1 -> H2 -> H3 -> H4, after the >= 14-day shadow. Then step 7.
--
-- ⚠ GRANTS. ARM\svc_WCSBDshBrd-Dev and -Prd hold SELECT on the VIEW canada.V_TC_Energy_NGTL_Outages
--   that reads this table (§13a item 1). Everything here is IN PLACE: the table keeps its object id
--   and Ids; nothing is renamed, swapped, dropped or re-created; the view is not touched (H7
--   refreshes it). The data transaction ends with a grant check and rolls back if one is gone.
--
-- WHAT IT CHANGES
--   Part 0  Read-only pre-checks: objects and the §13a column catalog; no partial earlier run; no
--           schema-bound reference; the legacy proc is not executing; the grants exist.
--   Part 1  Adds dlp_last_update DATETIME2(3) NULL, update_timestamp DATETIME NOT NULL DEFAULT
--           GETDATE(), IsDLP BIT NULL DEFAULT 0 (existing rows 0). API_Log_Id nullable.
--           IX_TC_Energy_NGTL_Outages_dlp_last_update.
--   Part 2  Decision C, L25-1, one transaction, on EVERY row (2020-04-25 ->): the legacy divided
--           FT-D (TJ/d) and the assumed heat value (GJ/10^3m^3) by 28.316846592 as if they were
--           volumes. Here
--             ABBCFTD, EGATFTD           -> ROUND(x * 28.316846592, 0)   (whole numbers)
--             4 x <Area>AssumedHeatValue -> ROUND(x * 28.316846592, 1)   (one decimal)
--           rounded in DECIMAL, then FLOAT - the same value arm.vw_Mako_NgtlOutages produces.
--           Guards: SKIPS (already done) when the extended property DLP_L25_1_Corrected exists on
--           the table; otherwise refuses unless the table holds >= 2,746 rows (§13a) and EVERY
--           non-NULL value x 28.316846592 lies within 1e-6 of a value at that scale - which held on
--           2,746 rows x 6 columns on 2026-12-16 and proves the columns hold divided published
--           values (§13a item 9). Sets the property on success. Volumes and NULLs are unchanged:
--           empty cells are already NULL (NULLIF(x, ''), §13a item 8), so the design's old step 3
--           is not needed.
--   Part 3  P8: staging.usp_TC_Energy_NGTL_Outages_Process divides only the 16 volume columns and
--           inserts IsDLP = 0. Runs only if Part 2 succeeded (or had already run): the patched proc
--           and the corrected history must go together.
--   Part 4  Grant post-check and a report.
-- If a part refuses, it raises an error and sets NOEXEC ON; later batches do not run.
--
-- REVERT
--   Proc: 2026-12-16_MakoTcEnergyNgtlOutages_Revert.sql restores it verbatim from the 2026-12-16
--   capture. Its guard refuses while DLP_L25_1_Corrected exists (the old proc would write divided
--   FT-D / heat values next to corrected history) unless its override is set.
--   Values: not reverted by design (§9.8). By hand, if ever needed: divide the six columns by
--   28.316846592 again and drop the extended property.
--   Schema: not reverted by design.
-- =====================================================================================

SET NOCOUNT ON;
GO

-- -------------------------------------------------------------------------------------
-- Part 0. Pre-checks - READ-ONLY.
-- -------------------------------------------------------------------------------------
DECLARE @Problems      NVARCHAR(4000) = N'',
        @Bad           NVARCHAR(2000),
        @MissingGrants NVARCHAR(1000),
        @HourCentral   INT            = DATEPART(HOUR, SYSDATETIMEOFFSET() AT TIME ZONE 'Central Standard Time');

IF (OBJECT_ID(N'canada.TC_Energy_NGTL_Outages', N'U') IS NULL
    OR OBJECT_ID(N'staging.TC_Energy_NGTL_Outages', N'U') IS NULL
    OR OBJECT_ID(N'staging.usp_TC_Energy_NGTL_Outages_Process', N'P') IS NULL
    OR OBJECT_ID(N'canada.V_TC_Energy_NGTL_Outages', N'V') IS NULL
    OR OBJECT_ID(N'vendor.API_Info_Log', N'U') IS NULL)
    BEGIN
        SET @Problems += N' The #25 table, its view, its staging table, its legacy proc or vendor.API_Info_Log is missing.';
    END

IF (ISNULL(COLUMNPROPERTY(OBJECT_ID(N'canada.TC_Energy_NGTL_Outages'), N'Id', 'IsIdentity'), 0) <> 1)
    BEGIN
        SET @Problems += N' Id is not an IDENTITY (verified 2026-12-16 that it is).';
    END

-- The legacy columns as read from the live catalog on 2026-12-16 (§13a item 1).
DECLARE @Expect TABLE (ColumnName SYSNAME NOT NULL, TypeName SYSNAME NOT NULL, MaxLength SMALLINT NOT NULL);

INSERT INTO @Expect (ColumnName, TypeName, MaxLength)
    VALUES (N'Id',                    N'int',      4),
           (N'RecordDate',            N'datetime', 8),
           (N'API_Log_Id',            N'int',      4),
           (N'GasDay',                N'date',     3),
           (N'USJRActualFlow',        N'float',    8),
           (N'USJRBaseCapability',    N'float',    8),
           (N'USJROutageCapability',  N'float',    8),
           (N'USJRImpact',            N'float',    8),
           (N'USJROutageDescription', N'nvarchar', 1000),
           (N'USJRAssumedHeatValue',  N'float',    8),
           (N'ABBCFTD',               N'float',    8),
           (N'ABBCActualFlow',        N'float',    8),
           (N'ABBCBaseCapability',    N'float',    8),
           (N'ABBCOutageCapability',  N'float',    8),
           (N'ABBCImpact',            N'float',    8),
           (N'ABBCOutageDescription', N'nvarchar', 1000),
           (N'ABBCAssumedHeatValue',  N'float',    8),
           (N'EGATFTD',               N'float',    8),
           (N'EGATActualFlow',        N'float',    8),
           (N'EGATBaseCapability',    N'float',    8),
           (N'EGATOutageCapability',  N'float',    8),
           (N'EGATImpact',            N'float',    8),
           (N'EGATOutageDescription', N'nvarchar', 1000),
           (N'EGATAssumedHeatValue',  N'float',    8),
           (N'OSDAActualFlow',        N'float',    8),
           (N'OSDABaseCapability',    N'float',    8),
           (N'OSDAOutageCapability',  N'float',    8),
           (N'OSDAImpact',            N'float',    8),
           (N'OSDAOutageDescription', N'nvarchar', 1000),
           (N'OSDAAssumedHeatValue',  N'float',    8);

SELECT @Bad = STRING_AGG(e.ColumnName, N', ')
    FROM @Expect AS e
        LEFT JOIN sys.columns AS c
            ON  c.object_id = OBJECT_ID(N'canada.TC_Energy_NGTL_Outages')
            AND c.name = e.ColumnName
    WHERE c.column_id IS NULL
       OR TYPE_NAME(c.user_type_id) <> e.TypeName
       OR c.max_length <> e.MaxLength;

IF (@Bad IS NOT NULL)
    BEGIN
        SET @Problems += CONCAT(N' Columns differ from the 2026-12-16 catalog: ', @Bad, N'.');
    END

IF ((
        SELECT COUNT(*)
            FROM sys.columns AS c
            WHERE c.object_id = OBJECT_ID(N'canada.TC_Energy_NGTL_Outages')
              AND c.name IN (N'dlp_last_update', N'update_timestamp', N'IsDLP')
    ) NOT IN (0, 3))
    BEGIN
        SET @Problems += N' Some but not all of the new columns exist (a partial earlier change; inspect by hand).';
    END

IF (EXISTS (
        SELECT 1
            FROM sys.columns AS c
            WHERE c.object_id = OBJECT_ID(N'canada.TC_Energy_NGTL_Outages')
              AND c.name = N'dlp_last_update'
              AND (TYPE_NAME(c.user_type_id) <> N'datetime2' OR c.scale <> 3)
    ))
    BEGIN
        SET @Problems += N' An existing dlp_last_update is not DATETIME2(3).';
    END

IF (EXISTS (
        SELECT 1
            FROM sys.sql_expression_dependencies AS d
            WHERE d.is_schema_bound_reference = 1
              AND d.referenced_id = OBJECT_ID(N'canada.TC_Energy_NGTL_Outages')
    ))
    BEGIN
        SET @Problems += N' A schema-bound object references the table; ALTER COLUMN would fail.';
    END

IF (EXISTS (
        SELECT 1
            FROM sys.dm_exec_requests AS r
                CROSS APPLY sys.dm_exec_sql_text(r.sql_handle) AS q
            WHERE r.session_id <> @@SPID
              AND q.dbid = DB_ID()
              AND q.objectid = OBJECT_ID(N'staging.usp_TC_Energy_NGTL_Outages_Process')
    ))
    BEGIN
        SET @Problems += N' The legacy #25 proc is executing right now; wait for the legacy run to finish.';
    END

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
        SET @Problems += CONCAT(N' The WCSB dashboard grants are ALREADY missing before this script (', @MissingGrants,
                                N'); restore them before running any TCEnergy hotfix.');
    END

IF (@HourCentral NOT BETWEEN 13 AND 15)
    BEGIN
        PRINT CONCAT(N'H3 warning: it is ', @HourCentral, N':xx Central; the runbook window is 13:00-16:00 (§9.7).');
    END

IF (@Problems <> N'')
    BEGIN
        RAISERROR(N'H3 refused, nothing changed:%s', 16, 1, @Problems);
        SET NOEXEC ON;
    END
ELSE
    BEGIN
        PRINT N'H3: pre-checks passed.';
    END
GO

-- -------------------------------------------------------------------------------------
-- Part 1. DLP columns (one ALTER), API_Log_Id nullable, index.
-- -------------------------------------------------------------------------------------
IF (COL_LENGTH(N'canada.TC_Energy_NGTL_Outages', N'dlp_last_update') IS NULL)
    BEGIN
        ALTER TABLE canada.TC_Energy_NGTL_Outages
            ADD dlp_last_update DATETIME2(3) NULL,
                update_timestamp    DATETIME     NOT NULL CONSTRAINT DF_TC_Energy_NGTL_Outages_update_timestamp DEFAULT (GETDATE()),
                IsDLP               BIT          NULL CONSTRAINT DF_TC_Energy_NGTL_Outages_IsDLP DEFAULT (0) WITH VALUES;
    END

IF (COLUMNPROPERTY(OBJECT_ID(N'canada.TC_Energy_NGTL_Outages'), N'API_Log_Id', 'AllowsNull') = 0)
    BEGIN
        ALTER TABLE canada.TC_Energy_NGTL_Outages ALTER COLUMN API_Log_Id INT NULL;
    END

PRINT N'H3 part 1: DLP columns in place; API_Log_Id nullable.';
GO

IF (NOT EXISTS (
        SELECT 1
            FROM sys.indexes
            WHERE object_id = OBJECT_ID(N'canada.TC_Energy_NGTL_Outages')
              AND name = N'IX_TC_Energy_NGTL_Outages_dlp_last_update'
    ))
    BEGIN
        CREATE NONCLUSTERED INDEX IX_TC_Energy_NGTL_Outages_dlp_last_update
            ON canada.TC_Energy_NGTL_Outages (dlp_last_update);
    END
GO

-- -------------------------------------------------------------------------------------
-- Part 2. L25-1: FT-D and heat value back to their published units - one transaction.
-- -------------------------------------------------------------------------------------
SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @Rows          INT,
        @BadFtd        INT,
        @BadHeat       INT,
        @Updated       INT,
        @MissingGrants NVARCHAR(1000),
        @PropValue     NVARCHAR(400),
        @Msg           NVARCHAR(2048);

BEGIN TRY
    IF (EXISTS (
            SELECT 1
                FROM sys.extended_properties AS ep
                WHERE ep.class = 1
                  AND ep.major_id = OBJECT_ID(N'canada.TC_Energy_NGTL_Outages')
                  AND ep.minor_id = 0
                  AND ep.name = N'DLP_L25_1_Corrected'
        ))
        BEGIN
            PRINT N'H3 part 2: DLP_L25_1_Corrected is set - FT-D and heat value were already corrected; skipped.';
        END
    ELSE
        BEGIN
            BEGIN TRANSACTION;

            SELECT @Rows = COUNT(*),
                   @BadFtd = ISNULL(SUM(CASE
                                            WHEN t.ABBCFTD IS NOT NULL
                                             AND ABS(t.ABBCFTD * 28.316846592E0 - ROUND(t.ABBCFTD * 28.316846592E0, 0)) > 1E-6 THEN 1
                                            ELSE 0
                                        END
                                      + CASE
                                            WHEN t.EGATFTD IS NOT NULL
                                             AND ABS(t.EGATFTD * 28.316846592E0 - ROUND(t.EGATFTD * 28.316846592E0, 0)) > 1E-6 THEN 1
                                            ELSE 0
                                        END), 0),
                   @BadHeat = ISNULL(SUM(CASE
                                             WHEN t.USJRAssumedHeatValue IS NOT NULL
                                              AND ABS(t.USJRAssumedHeatValue * 28.316846592E0 - ROUND(t.USJRAssumedHeatValue * 28.316846592E0, 1)) > 1E-6 THEN 1
                                             ELSE 0
                                         END
                                       + CASE
                                             WHEN t.ABBCAssumedHeatValue IS NOT NULL
                                              AND ABS(t.ABBCAssumedHeatValue * 28.316846592E0 - ROUND(t.ABBCAssumedHeatValue * 28.316846592E0, 1)) > 1E-6 THEN 1
                                             ELSE 0
                                         END
                                       + CASE
                                             WHEN t.EGATAssumedHeatValue IS NOT NULL
                                              AND ABS(t.EGATAssumedHeatValue * 28.316846592E0 - ROUND(t.EGATAssumedHeatValue * 28.316846592E0, 1)) > 1E-6 THEN 1
                                             ELSE 0
                                         END
                                       + CASE
                                             WHEN t.OSDAAssumedHeatValue IS NOT NULL
                                              AND ABS(t.OSDAAssumedHeatValue * 28.316846592E0 - ROUND(t.OSDAAssumedHeatValue * 28.316846592E0, 1)) > 1E-6 THEN 1
                                             ELSE 0
                                         END), 0)
                FROM canada.TC_Energy_NGTL_Outages AS t WITH (TABLOCKX, HOLDLOCK);

            IF (@Rows < 2746 OR @BadFtd <> 0 OR @BadHeat <> 0)
                BEGIN
                    SET @Msg = CONCAT(N'H3 part 2 refused: ', @Rows, N' row(s) (>= 2,746 expected, §13a); ', @BadFtd,
                                      N' FT-D cell(s) and ', @BadHeat, N' heat-value cell(s) are NOT a divided whole / one-decimal value',
                                      N' (x 28.316846592 not within 1e-6 of one). They may already be corrected, or the legacy wrote new units. Nothing changed.');
                    THROW 51723, @Msg, 1;
                END

            UPDATE t
                SET t.ABBCFTD = CAST(ROUND(CAST(t.ABBCFTD * 28.316846592E0 AS DECIMAL(19,6)), 0) AS FLOAT),
                    t.EGATFTD = CAST(ROUND(CAST(t.EGATFTD * 28.316846592E0 AS DECIMAL(19,6)), 0) AS FLOAT),
                    t.USJRAssumedHeatValue = CAST(ROUND(CAST(t.USJRAssumedHeatValue * 28.316846592E0 AS DECIMAL(19,6)), 1) AS FLOAT),
                    t.ABBCAssumedHeatValue = CAST(ROUND(CAST(t.ABBCAssumedHeatValue * 28.316846592E0 AS DECIMAL(19,6)), 1) AS FLOAT),
                    t.EGATAssumedHeatValue = CAST(ROUND(CAST(t.EGATAssumedHeatValue * 28.316846592E0 AS DECIMAL(19,6)), 1) AS FLOAT),
                    t.OSDAAssumedHeatValue = CAST(ROUND(CAST(t.OSDAAssumedHeatValue * 28.316846592E0 AS DECIMAL(19,6)), 1) AS FLOAT)
                FROM canada.TC_Energy_NGTL_Outages AS t;

            SET @Updated = @@ROWCOUNT;

            SET @PropValue = CONCAT(N'TCEnergy H3 ', CONVERT(NVARCHAR(19), SYSUTCDATETIME(), 120),
                                    N' UTC: ABBCFTD/EGATFTD x28.316846592 to whole TJ/d, 4 AssumedHeatValue x28.316846592 to one decimal GJ/10^3m^3 (L25-1), ',
                                    @Updated, N' row(s).');

            EXEC sys.sp_addextendedproperty
                @name = N'DLP_L25_1_Corrected',
                @value = @PropValue,
                @level0type = N'SCHEMA', @level0name = N'canada',
                @level1type = N'TABLE',  @level1name = N'TC_Energy_NGTL_Outages';

            -- Grant post-check inside the transaction (§9.7): the view over this table is granted.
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
                    SET @Msg = CONCAT(N'H3 part 2: GRANT POST-CHECK FAILED (', @MissingGrants, N'). Rolled back.');
                    THROW 51729, @Msg, 1;
                END

            COMMIT TRANSACTION;

            PRINT CONCAT(N'H3 part 2: FT-D and heat value restored to published units on ', @Updated, N' row(s); DLP_L25_1_Corrected set.');
        END
END TRY
BEGIN CATCH
    IF (XACT_STATE() <> 0)
        BEGIN
            ROLLBACK TRANSACTION;
        END

    SET @Msg = CONCAT(N'H3 part 2 FAILED (', ERROR_NUMBER(), N'): ', ERROR_MESSAGE(), N' Nothing changed; the proc patch below will not run.');
    RAISERROR(N'%s', 16, 1, @Msg);
    SET NOEXEC ON;
END CATCH
GO

-- -------------------------------------------------------------------------------------
-- Part 3. P8 patch of staging.usp_TC_Energy_NGTL_Outages_Process.
-- Body: production's definition captured 2026-12-16 (sys.sql_modules), kept in its original
-- layout so it diffs against the capture. Changed lines are marked "DLP".
-- -------------------------------------------------------------------------------------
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

			-- DLP 2026-12-16 (TCEnergy H3, design L25-1, P8): only the 16 volume columns (10^3m^3/d) are
			-- divided by @ConversionRate; FT-D (TJ/d) and the assumed heat value (GJ/10^3m^3) are stored
			-- as published, matching the corrected history and arm.vw_Mako_NgtlOutages.
			;WITH Src AS (
				SELECT RecordDate,
					   API_Log_Id,
					   TRY_CAST(NULLIF([Gas Day], '') AS DATE) GasDay,
					   TRY_CAST(NULLIF([USJR Actual Flow (10^3m^3/d)], '') AS FLOAT) / @ConversionRate USJRActualFlow,
					   TRY_CAST(NULLIF([USJR Base Capability (10^3m^3/d)], '') AS FLOAT) / @ConversionRate USJRBaseCapability,
					   TRY_CAST(NULLIF([USJR Outage Capability (10^3m^3/d)], '') AS FLOAT) / @ConversionRate USJROutageCapability,
					   TRY_CAST(NULLIF([USJR Impact (10^3m^3/d)], '') AS FLOAT) / @ConversionRate USJRImpact,
					   NULLIF([USJR Outage Description], '') USJROutageDescription,
					   TRY_CAST(NULLIF([USJR Assumed Heat Value (GJ/10^3m^3)], '') AS FLOAT) USJRAssumedHeatValue,		-- DLP: not divided
					   TRY_CAST(NULLIF([AB/BC FT-D (TJ/d)], '') AS FLOAT) ABBCFTD,										-- DLP: not divided
					   TRY_CAST(NULLIF([AB/BC Actual Flow (10^3m^3/d)], '') AS FLOAT) / @ConversionRate ABBCActualFlow,
					   TRY_CAST(NULLIF([AB/BC Base Capability (10^3m^3/d)], '') AS FLOAT) / @ConversionRate ABBCBaseCapability,
					   TRY_CAST(NULLIF([AB/BC Outage Capability (10^3m^3/d)], '') AS FLOAT) / @ConversionRate ABBCOutageCapability,
					   TRY_CAST(NULLIF([AB/BC Impact (10^3m^3/d)], '') AS FLOAT) / @ConversionRate ABBCImpact,
					   NULLIF([AB/BC Outage Description], '') ABBCOutageDescription,
					   TRY_CAST(NULLIF([AB/BC Assumed Heat Value (GJ/10^3m^3)], '') AS FLOAT) ABBCAssumedHeatValue,	-- DLP: not divided
					   TRY_CAST(NULLIF([EGAT FT-D (TJ/d)], '') AS FLOAT) EGATFTD,										-- DLP: not divided
					   TRY_CAST(NULLIF([EGAT Actual Flow (10^3m^3/d)], '') AS FLOAT) / @ConversionRate EGATActualFlow,
					   TRY_CAST(NULLIF([EGAT Base Capability (10^3m^3/d)], '') AS FLOAT) / @ConversionRate EGATBaseCapability,
					   TRY_CAST(NULLIF([EGAT Outage Capability (10^3m^3/d)], '') AS FLOAT) / @ConversionRate EGATOutageCapability,
					   TRY_CAST(NULLIF([EGAT Impact (10^3m^3/d)], '') AS FLOAT) / @ConversionRate EGATImpact,
					   NULLIF([EGAT Outage Description], '') EGATOutageDescription,
					   TRY_CAST(NULLIF([EGAT Assumed Heat Value (GJ/10^3m^3)], '') AS FLOAT) EGATAssumedHeatValue,		-- DLP: not divided
					   TRY_CAST(NULLIF([OSDA Actual Flow (10^3m^3/d)], '') AS FLOAT) / @ConversionRate OSDAActualFlow,
					   TRY_CAST(NULLIF([OSDA Base Capability (10^3m^3/d)], '') AS FLOAT) / @ConversionRate OSDABaseCapability,
					   TRY_CAST(NULLIF([OSDA Outage Capability (10^3m^3/d)], '') AS FLOAT) / @ConversionRate OSDAOutageCapability,
					   TRY_CAST(NULLIF([OSDA Impact (10^3m^3/d)], '') AS FLOAT) / @ConversionRate OSDAImpact,
					   NULLIF([OSDA Outage Description], '') OSDAOutageDescription,
					   TRY_CAST(NULLIF([OSDA Assumed Heat Value (GJ/10^3m^3)], '') AS FLOAT) OSDAAssumedHeatValue		-- DLP: not divided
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
				OSDAImpact, OSDAOutageDescription, OSDAAssumedHeatValue,
				IsDLP)																			-- DLP
			VALUES
				(S.RecordDate, S.API_Log_Id, S.GasDay, S.USJRActualFlow, S.USJRBaseCapability, S.USJROutageCapability, S.USJRImpact, S.USJROutageDescription, S.USJRAssumedHeatValue,
				S.ABBCFTD, S.ABBCActualFlow, S.ABBCBaseCapability, S.ABBCOutageCapability, S.ABBCImpact, S.ABBCOutageDescription, S.ABBCAssumedHeatValue, S.EGATFTD, S.EGATActualFlow,
				S.EGATBaseCapability, S.EGATOutageCapability, S.EGATImpact, S.EGATOutageDescription, S.EGATAssumedHeatValue, S.OSDAActualFlow, S.OSDABaseCapability, S.OSDAOutageCapability,
				S.OSDAImpact, S.OSDAOutageDescription, S.OSDAAssumedHeatValue,
				0)																				-- DLP: IsDLP = 0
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
				OSDAAssumedHeatValue = S.OSDAAssumedHeatValue;	-- DLP: DLP columns / IsDLP deliberately untouched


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
-- Part 4. Grant post-check and report.
-- -------------------------------------------------------------------------------------
SET NOCOUNT ON;

DECLARE @MissingGrants NVARCHAR(1000),
        @Msg           NVARCHAR(2048),
        @Rows          INT,
        @FtdMin        FLOAT,
        @FtdMax        FLOAT;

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
        SET @Msg = CONCAT(N'H3 GRANT POST-CHECK FAILED: ', @MissingGrants, N'. Restore the grants now; the WCSB dashboard is cut off.');
        THROW 51729, @Msg, 1;
    END

SELECT @Rows = COUNT(*),
       @FtdMin = MIN(ABBCFTD),
       @FtdMax = MAX(ABBCFTD)
    FROM canada.TC_Energy_NGTL_Outages;

PRINT CONCAT(N'H3 done: canada.TC_Energy_NGTL_Outages holds ', @Rows, N' row(s); ABBCFTD now ', @FtdMin, N'..', @FtdMax,
             N' TJ/d; legacy proc patched; WCSB dashboard grants intact.');
GO

SET NOEXEC OFF;
GO
