USE [Mako];
GO

-- =====================================================================================
-- Gaslytics H2b - Mako: swap the rebuilt V1 in, and re-point the legacy V2 proc at it
-- (design §8.1 step 3, §8.5 H2b, P7, P8; §12a grants)
--
-- WHERE IT RUNS    ARMH-OPSDB01 / Mako. 🔒 PROD write: owner only.
-- ORDER (§9)       Step 8.3: after API_Info 63/64/65 are inactive (8.1) and H2a has
--                  finished BOTH parts (8.2). Then H3 (8.4) and H4b (8.5) straight after.
--
-- WHAT IT CHANGES
--   1. Pre-checks (read-only; the per-day recount scans _New and takes minutes):
--      legacy row 65 inactive; H2a's V1_PART_COMPLETE and V2_PART_COMPLETE recorded; V1 and V2
--      not written since their part was copied; every flow day's row count in _New equals
--      the expected count H2a recorded (and no day is in _New that H2a did not build);
--      vendor.v_Gaslytics_Pipeline_Flows has its 2026-12-16 shape. Any failure: no change.
--   2. ONE transaction (readers are blocked only for its duration - seconds):
--        V1 -> vendor.Gaslytics_Pipeline_Flows_Old (and its PK -> <name>_Old);
--        vendor.Gaslytics_Pipeline_Flows_New -> vendor.Gaslytics_Pipeline_Flows, its PK ->
--        PK_Gaslytics_Pipeline_Flows (the conduit index already has its final name);
--        every explicit permission V1 carried is re-issued on the new V1 - permissions
--        belong to the object, so they stayed on _Old - including GRANT SELECT to
--        ARM\svc_WCSBDshBrd-Dev and ARM\svc_WCSBDshBrd-Prd (the WCSB dashboard, §12a),
--        which are also granted explicitly when those users exist;
--        sp_refreshview on every view that read V1; then it VERIFIES, still inside the
--        transaction, that every permission is present on the new V1 and that
--        vendor.v_Gaslytics_Pipeline_Flows still returns its 38 columns with the same names,
--        order and types - else it rolls everything back. Records BuildEvent 'SWAP'.
--   3. P8: staging.usp_API_Gaslytics_Pipeline_Flows_Process_V2 now MERGEs into V1 (not V2),
--      with pipelineId in its ROW_NUMBER partition and its MERGE ON (the G2 key; also fixes
--      D11), and sets IsDLP = 0 / update_timestamp. It never touches dlp_last_update. A
--      rollback (§8.7) is then just: disable the merge step, re-activate API_Info 63/64/65.
--   V2 itself is not touched; it freezes here. Its view moves to V1 in H4b.
-- RE-RUNNABLE      After a successful swap, re-running skips step 2 and re-applies step 3.
-- REVERT           Step 3: 2026-12-16_MakoGaslyticsPipelineFlowsSwap_Revert.sql (verbatim
--                  2026-12-16 proc). Undoing the renames is not planned (§8.7): possible only
--                  while _Old exists, by renaming back and re-issuing _Old's grants by hand.
-- =====================================================================================

SET NOCOUNT ON;
GO

-- -------------------------------------------------------------------------------------
-- 1. Pre-checks (and the build applock, so H2a cannot run during the swap).
-- -------------------------------------------------------------------------------------
DECLARE @Problems    NVARCHAR(2000) = N'',
        @Bad         NVARCHAR(1000),
        @Lock        INT,
        @UtcOffsetMi INT            = DATEDIFF(MINUTE, SYSUTCDATETIME(), SYSDATETIME()),
        @V1Write     DATETIME,
        @V2Write     DATETIME,
        @V1Done      DATETIME2(3),
        @V2Done      DATETIME2(3);

IF (OBJECT_ID(N'vendor.Gaslytics_Pipeline_Flows_New', N'U') IS NULL)
    BEGIN
        IF (OBJECT_ID(N'vendor.Gaslytics_Pipeline_Flows_Old', N'U') IS NOT NULL
            AND COL_LENGTH(N'vendor.Gaslytics_Pipeline_Flows', N'dlp_last_update') IS NOT NULL)
            BEGIN
                PRINT N'H2b: the swap has already been done; only the legacy proc patch (step 3) is re-applied.';
            END
        ELSE
            BEGIN
                RAISERROR(N'H2b refused: vendor.Gaslytics_Pipeline_Flows_New does not exist - run H2a first. Nothing changed.', 16, 1);
                SET NOEXEC ON;
            END
    END
ELSE
    BEGIN
        IF (OBJECT_ID(N'vendor.Gaslytics_Pipeline_Flows_Old', N'U') IS NOT NULL)
            BEGIN
                SET @Problems += N' vendor.Gaslytics_Pipeline_Flows_Old already exists.';
            END

        IF (EXISTS (
                SELECT 1
                    FROM vendor.API_Info
                    WHERE Id IN (63, 64, 65)
                      AND ISNULL(IsActive, 0) = 1
            ))
            BEGIN
                SET @Problems += N' vendor.API_Info 63/64/65 are not all inactive (§9 step 8.1).';
            END

        SELECT @V1Done = MAX(CASE WHEN e.EventName = 'V1_PART_COMPLETE' THEN e.EventAtUtc END),
               @V2Done = MAX(CASE WHEN e.EventName = 'V2_PART_COMPLETE' THEN e.EventAtUtc END)
            FROM vendor.Gaslytics_Pipeline_Flows_BuildEvent AS e;

        IF (@V1Done IS NULL OR @V2Done IS NULL)
            BEGIN
                SET @Problems += N' H2a has not completed both parts (BuildEvent V1_PART_COMPLETE / V2_PART_COMPLETE).';
            END

        -- last_user_update is server-local time; the build events are UTC.
        SELECT @V1Write = MAX(CASE WHEN u.object_id = OBJECT_ID(N'vendor.Gaslytics_Pipeline_Flows') THEN u.last_user_update END),
               @V2Write = MAX(CASE WHEN u.object_id = OBJECT_ID(N'vendor.Gaslytics_Pipeline_Flows_V2') THEN u.last_user_update END)
            FROM sys.dm_db_index_usage_stats AS u
            WHERE u.database_id = DB_ID()
              AND u.object_id IN (OBJECT_ID(N'vendor.Gaslytics_Pipeline_Flows'), OBJECT_ID(N'vendor.Gaslytics_Pipeline_Flows_V2'));

        IF (@V1Write > DATEADD(MINUTE, @UtcOffsetMi, @V1Done))
            BEGIN
                SET @Problems += CONCAT(N' V1 was written (', CONVERT(CHAR(19), @V1Write, 120), N') after its rows were copied; re-check before swapping.');
            END

        IF (@V2Write > DATEADD(MINUTE, @UtcOffsetMi, @V2Done))
            BEGIN
                SET @Problems += CONCAT(N' V2 was written (', CONVERT(CHAR(19), @V2Write, 120), N') after its rows were copied; rebuild those months first.');
            END

        IF (EXISTS (
                SELECT 1
                    FROM vendor.Gaslytics_Pipeline_Flows_BuildDay
                    WHERE ActualRows <> ExpectedRows
            ))
            BEGIN
                SET @Problems += N' BuildDay records a day whose actual rows differ from the expected rows.';
            END

        IF (OBJECT_ID(N'vendor.PK_Gaslytics_Pipeline_Flows_New', N'PK') IS NULL)
            BEGIN
                SET @Problems += N' _New has no PK_Gaslytics_Pipeline_Flows_New.';
            END

        -- The V1 view must still have its 2026-12-16 shape (it is re-checked after the swap).
        DECLARE @ViewShape TABLE (Ord INT NOT NULL PRIMARY KEY, ColumnName SYSNAME NOT NULL, TypeName SYSNAME NOT NULL, MaxLength SMALLINT NOT NULL);

        INSERT INTO @ViewShape (Ord, ColumnName, TypeName, MaxLength)
            VALUES ( 1, N'Id',                      N'int',      4),   ( 2, N'flowDate',             N'date',     3),
                   ( 3, N'lastModifiedDate',        N'datetime', 8),   ( 4, N'dateFrequency',        N'nvarchar', 300),
                   ( 5, N'dateFrequencyDesc',       N'nvarchar', 300), ( 6, N'nominationCycle',      N'nvarchar', 300),
                   ( 7, N'legacyPointLogicPointId', N'int',      4),   ( 8, N'legacyPointLogicLciId', N'nvarchar', 300),
                   ( 9, N'legacyBentekPointId',     N'int',      4),   (10, N'componentPointId',     N'nvarchar', 300),
                   (11, N'componentCreateDate',     N'datetime', 8),   (12, N'pipelineOperatorName', N'nvarchar', 300),
                   (13, N'pipelineName',            N'nvarchar', 300), (14, N'pointName',            N'nvarchar', 300),
                   (15, N'meterTypePrimary',        N'nvarchar', 300), (16, N'meterTypeSecondary',   N'nvarchar', 300),
                   (17, N'locationTypeCode',        N'nvarchar', 300), (18, N'locationDescription',  N'nvarchar', 300),
                   (19, N'flowDirection',           N'nvarchar', 300), (20, N'flowDirectionCode',    N'nvarchar', 300),
                   (21, N'zone',                    N'nvarchar', 300), (22, N'connectingParty',      N'nvarchar', 300),
                   (23, N'locProp',                 N'int',      4),   (24, N'pointIsActive',        N'nvarchar', 300),
                   (25, N'domain',                  N'nvarchar', 300), (26, N'region',               N'nvarchar', 300),
                   (27, N'subregion',               N'nvarchar', 300), (28, N'state',                N'nvarchar', 300),
                   (29, N'county',                  N'nvarchar', 300), (30, N'producingArea',        N'nvarchar', 300),
                   (31, N'latitude',                N'float',    8),   (32, N'longitude',            N'float',    8),
                   (33, N'designCapacity',          N'float',    8),   (34, N'uom',                  N'nvarchar', 300),
                   (35, N'operationalCapacity',     N'float',    8),   (36, N'scheduledVolume',      N'float',    8),
                   (37, N'utilization',             N'float',    8),   (38, N'bestAvailable',        N'bit',      1);

        SELECT @Bad = STRING_AGG(CONCAT(N'#', ISNULL(e.Ord, a.column_id), N' ', ISNULL(e.ColumnName, a.name)), N', ')
            FROM @ViewShape AS e
                FULL JOIN (
                    SELECT c.column_id, c.name, TYPE_NAME(c.user_type_id) AS TypeName, c.max_length
                        FROM sys.columns AS c
                        WHERE c.object_id = OBJECT_ID(N'vendor.v_Gaslytics_Pipeline_Flows')
                ) AS a
                    ON a.column_id = e.Ord
            WHERE e.Ord IS NULL
               OR a.column_id IS NULL
               OR a.name <> e.ColumnName
               OR a.TypeName <> e.TypeName
               OR a.max_length <> e.MaxLength;

        IF (@Bad IS NOT NULL)
            BEGIN
                SET @Problems += CONCAT(N' vendor.v_Gaslytics_Pipeline_Flows differs from its 2026-12-16 shape: ', @Bad, N'.');
            END

        IF (@Problems = N'')
            BEGIN
                EXEC @Lock = sp_getapplock @Resource = N'Mako.vendor.Gaslytics_Pipeline_Flows.Build', @LockMode = 'Exclusive',
                                           @LockOwner = 'Session', @LockTimeout = 0;

                IF (@Lock < 0)
                    BEGIN
                        SET @Problems += N' Another session holds the build lock (H2a is running).';
                    END
            END

        IF (@Problems = N'')
            BEGIN
                RAISERROR(N'H2b: recounting every flow day in _New against H2a''s expected counts (read-only, minutes)...', 0, 1) WITH NOWAIT;

                SELECT @Bad = STRING_AGG(CONCAT(CONVERT(CHAR(10), y.flowDate, 23), N' expected ', y.ExpectedRows, N' found ', y.ActualRows), N'; ')
                    FROM (
                        SELECT TOP (10) ISNULL(b.flowDate, a.flowDate) AS flowDate,
                               ISNULL(b.ExpectedRows, 0) AS ExpectedRows,
                               ISNULL(a.ActualRows, 0) AS ActualRows
                            FROM vendor.Gaslytics_Pipeline_Flows_BuildDay AS b
                                FULL JOIN (
                                    SELECT n.flowDate, COUNT_BIG(*) AS ActualRows
                                        FROM vendor.Gaslytics_Pipeline_Flows_New AS n
                                        GROUP BY n.flowDate
                                ) AS a
                                    ON a.flowDate = b.flowDate
                            WHERE ISNULL(b.ExpectedRows, 0) <> ISNULL(a.ActualRows, 0)
                            ORDER BY ISNULL(b.flowDate, a.flowDate)
                    ) AS y;

                IF (@Bad IS NOT NULL)
                    BEGIN
                        SET @Problems += CONCAT(N' Per-day counts in _New do not match H2a''s expected counts: ', @Bad, N'.');
                    END
            END

        IF (@Problems <> N'')
            BEGIN
                IF (APPLOCK_MODE(N'public', N'Mako.vendor.Gaslytics_Pipeline_Flows.Build', N'Session') <> N'NoLock')
                    BEGIN
                        EXEC sp_releaseapplock @Resource = N'Mako.vendor.Gaslytics_Pipeline_Flows.Build', @LockOwner = 'Session';
                    END

                RAISERROR(N'H2b refused, nothing changed:%s', 16, 1, @Problems);
                SET NOEXEC ON;
            END
        ELSE
            BEGIN
                PRINT N'H2b: pre-checks passed.';
            END
    END
GO

-- -------------------------------------------------------------------------------------
-- 2. The swap: renames, grants, view refresh and verification in ONE transaction.
-- -------------------------------------------------------------------------------------
SET NOCOUNT ON;
SET XACT_ABORT ON;
-- The renames need a schema-modification lock on V1, which every reader blocks (NOLOCK
-- included). Wait at most 60 s for it; on timeout (Msg 1222) everything rolls back and the
-- step can simply be re-run, instead of queueing every new reader behind the swap.
SET LOCK_TIMEOUT 60000;

DECLARE @OldPk    SYSNAME,
        @ObjName  NVARCHAR(400),
        @NewName  SYSNAME,
        @sql      NVARCHAR(MAX),
        @Bad      NVARCHAR(2000),
        @Msg      NVARCHAR(2048),
        @PermsOld INT,
        @ViewsRefreshed INT;

DECLARE @Views TABLE (ViewName NVARCHAR(300) NOT NULL PRIMARY KEY);

DECLARE @Perms TABLE
(
    Seq            INT           IDENTITY(1, 1) NOT NULL PRIMARY KEY,
    StateDesc      NVARCHAR(60)  NOT NULL,
    PermissionName NVARCHAR(128) NOT NULL,
    Grantee        SYSNAME       NOT NULL,
    ColumnName     SYSNAME       NULL
);

DECLARE @ViewShape TABLE (Ord INT NOT NULL PRIMARY KEY, ColumnName SYSNAME NOT NULL, TypeName SYSNAME NOT NULL, MaxLength SMALLINT NOT NULL);

IF (OBJECT_ID(N'vendor.Gaslytics_Pipeline_Flows_New', N'U') IS NULL)
    BEGIN
        PRINT N'H2b step 2: nothing to swap (already done).';
    END
ELSE
    BEGIN
        INSERT INTO @ViewShape (Ord, ColumnName, TypeName, MaxLength)
            VALUES ( 1, N'Id',                      N'int',      4),   ( 2, N'flowDate',             N'date',     3),
                   ( 3, N'lastModifiedDate',        N'datetime', 8),   ( 4, N'dateFrequency',        N'nvarchar', 300),
                   ( 5, N'dateFrequencyDesc',       N'nvarchar', 300), ( 6, N'nominationCycle',      N'nvarchar', 300),
                   ( 7, N'legacyPointLogicPointId', N'int',      4),   ( 8, N'legacyPointLogicLciId', N'nvarchar', 300),
                   ( 9, N'legacyBentekPointId',     N'int',      4),   (10, N'componentPointId',     N'nvarchar', 300),
                   (11, N'componentCreateDate',     N'datetime', 8),   (12, N'pipelineOperatorName', N'nvarchar', 300),
                   (13, N'pipelineName',            N'nvarchar', 300), (14, N'pointName',            N'nvarchar', 300),
                   (15, N'meterTypePrimary',        N'nvarchar', 300), (16, N'meterTypeSecondary',   N'nvarchar', 300),
                   (17, N'locationTypeCode',        N'nvarchar', 300), (18, N'locationDescription',  N'nvarchar', 300),
                   (19, N'flowDirection',           N'nvarchar', 300), (20, N'flowDirectionCode',    N'nvarchar', 300),
                   (21, N'zone',                    N'nvarchar', 300), (22, N'connectingParty',      N'nvarchar', 300),
                   (23, N'locProp',                 N'int',      4),   (24, N'pointIsActive',        N'nvarchar', 300),
                   (25, N'domain',                  N'nvarchar', 300), (26, N'region',               N'nvarchar', 300),
                   (27, N'subregion',               N'nvarchar', 300), (28, N'state',                N'nvarchar', 300),
                   (29, N'county',                  N'nvarchar', 300), (30, N'producingArea',        N'nvarchar', 300),
                   (31, N'latitude',                N'float',    8),   (32, N'longitude',            N'float',    8),
                   (33, N'designCapacity',          N'float',    8),   (34, N'uom',                  N'nvarchar', 300),
                   (35, N'operationalCapacity',     N'float',    8),   (36, N'scheduledVolume',      N'float',    8),
                   (37, N'utilization',             N'float',    8),   (38, N'bestAvailable',        N'bit',      1);

        -- Captured BEFORE the renames: who reads V1, and which permissions V1 carries.
        INSERT INTO @Views (ViewName)
            SELECT DISTINCT QUOTENAME(OBJECT_SCHEMA_NAME(d.referencing_id)) + N'.' + QUOTENAME(OBJECT_NAME(d.referencing_id))
                FROM sys.sql_expression_dependencies AS d
                    JOIN sys.views AS v
                        ON v.object_id = d.referencing_id
                WHERE d.referenced_id = OBJECT_ID(N'vendor.Gaslytics_Pipeline_Flows')
                   OR (d.referenced_schema_name = N'vendor' AND d.referenced_entity_name = N'Gaslytics_Pipeline_Flows');

        INSERT INTO @Perms (StateDesc, PermissionName, Grantee, ColumnName)
            SELECT p.state_desc,
                   p.permission_name,
                   dp.name,
                   CASE WHEN p.minor_id > 0 THEN COL_NAME(p.major_id, p.minor_id) END
                FROM sys.database_permissions AS p
                    JOIN sys.database_principals AS dp
                        ON dp.principal_id = p.grantee_principal_id
                WHERE p.class = 1
                  AND p.major_id = OBJECT_ID(N'vendor.Gaslytics_Pipeline_Flows');

        SET @PermsOld = @@ROWCOUNT;

        SELECT @OldPk = kc.name
            FROM sys.key_constraints AS kc
            WHERE kc.parent_object_id = OBJECT_ID(N'vendor.Gaslytics_Pipeline_Flows')
              AND kc.type = 'PK';

        BEGIN TRANSACTION;

        EXEC sp_rename N'vendor.Gaslytics_Pipeline_Flows', N'Gaslytics_Pipeline_Flows_Old', N'OBJECT';

        IF (@OldPk IS NOT NULL)
            BEGIN
                SET @ObjName = N'vendor.' + QUOTENAME(@OldPk);
                SET @NewName = LEFT(@OldPk, 124) + N'_Old';
                EXEC sp_rename @ObjName, @NewName, N'OBJECT';
            END

        EXEC sp_rename N'vendor.Gaslytics_Pipeline_Flows_New', N'Gaslytics_Pipeline_Flows', N'OBJECT';
        EXEC sp_rename N'vendor.PK_Gaslytics_Pipeline_Flows_New', N'PK_Gaslytics_Pipeline_Flows', N'OBJECT';

        -- Re-issue V1's explicit permissions on the new table (dynamic: the name now binds to it).
        SELECT @sql = STRING_AGG(CAST(
                          CASE WHEN p.StateDesc = N'DENY' THEN N'DENY ' ELSE N'GRANT ' END
                        + p.PermissionName + N' ON vendor.Gaslytics_Pipeline_Flows'
                        + CASE WHEN p.ColumnName IS NOT NULL THEN N' (' + QUOTENAME(p.ColumnName) + N')' ELSE N'' END
                        + N' TO ' + QUOTENAME(p.Grantee)
                        + CASE WHEN p.StateDesc = N'GRANT_WITH_GRANT_OPTION' THEN N' WITH GRANT OPTION' ELSE N'' END
                        + N';' AS NVARCHAR(MAX)), NCHAR(10))
            FROM @Perms AS p;

        IF (@sql IS NOT NULL)
            BEGIN
                EXEC (@sql);
            END

        -- The dashboard's two service accounts read V1 directly (§12a). Granted explicitly as
        -- well, so the grant cannot depend on the capture above.
        IF (DATABASE_PRINCIPAL_ID(N'ARM\svc_WCSBDshBrd-Dev') IS NOT NULL)
            BEGIN
                EXEC (N'GRANT SELECT ON vendor.Gaslytics_Pipeline_Flows TO [ARM\svc_WCSBDshBrd-Dev];');
            END

        IF (DATABASE_PRINCIPAL_ID(N'ARM\svc_WCSBDshBrd-Prd') IS NOT NULL)
            BEGIN
                EXEC (N'GRANT SELECT ON vendor.Gaslytics_Pipeline_Flows TO [ARM\svc_WCSBDshBrd-Prd];');
            END

        -- Verify: every captured permission is on the new V1 ...
        SELECT @Bad = STRING_AGG(CONCAT(p.StateDesc, N' ', p.PermissionName, N' TO ', p.Grantee, N' ', p.ColumnName), N'; ')
            FROM @Perms AS p
            WHERE NOT EXISTS (
                    SELECT 1
                        FROM sys.database_permissions AS q
                            JOIN sys.database_principals AS dp
                                ON dp.principal_id = q.grantee_principal_id
                        WHERE q.class = 1
                          AND q.major_id = OBJECT_ID(N'vendor.Gaslytics_Pipeline_Flows')
                          AND q.permission_name COLLATE DATABASE_DEFAULT = p.PermissionName
                          AND q.state_desc COLLATE DATABASE_DEFAULT = p.StateDesc
                          AND dp.name = p.Grantee
                          AND ISNULL(COL_NAME(q.major_id, q.minor_id), N'') = ISNULL(p.ColumnName, N'')
                  );

        IF (@Bad IS NOT NULL)
            BEGIN
                ROLLBACK TRANSACTION;
                SET @Msg = CONCAT(N'H2b swap ROLLED BACK: permissions missing on the new V1: ', @Bad);
                THROW 51640, @Msg, 1;
            END

        -- ... and both dashboard accounts can SELECT it, where they exist.
        IF (EXISTS (
                SELECT 1
                    FROM (VALUES (N'ARM\svc_WCSBDshBrd-Dev'), (N'ARM\svc_WCSBDshBrd-Prd')) AS a (Grantee)
                    WHERE DATABASE_PRINCIPAL_ID(a.Grantee) IS NOT NULL
                      AND NOT EXISTS (
                            SELECT 1
                                FROM sys.database_permissions AS q
                                WHERE q.class = 1
                                  AND q.major_id = OBJECT_ID(N'vendor.Gaslytics_Pipeline_Flows')
                                  AND q.minor_id = 0
                                  AND q.permission_name = N'SELECT'
                                  AND q.state IN ('G', 'W')
                                  AND q.grantee_principal_id = DATABASE_PRINCIPAL_ID(a.Grantee)
                          )
            ))
            BEGIN
                ROLLBACK TRANSACTION;
                THROW 51641, N'H2b swap ROLLED BACK: SELECT on the new V1 is missing for ARM\svc_WCSBDshBrd-Dev or -Prd.', 1;
            END

        -- Refresh every view that read V1 by name.
        SELECT @sql = STRING_AGG(CAST(N'EXEC sp_refreshview N''' + REPLACE(v.ViewName, N'''', N'''''') + N''';' AS NVARCHAR(MAX)), NCHAR(10))
            FROM @Views AS v;

        IF (@sql IS NOT NULL)
            BEGIN
                EXEC (@sql);
            END

        -- vendor.v_Gaslytics_Pipeline_Flows: same 38 columns, names, order and types.
        SET @Bad = NULL;

        SELECT @Bad = STRING_AGG(CONCAT(N'#', ISNULL(e.Ord, a.column_id), N' ', ISNULL(e.ColumnName, a.name)), N', ')
            FROM @ViewShape AS e
                FULL JOIN (
                    SELECT c.column_id, c.name, TYPE_NAME(c.user_type_id) AS TypeName, c.max_length
                        FROM sys.columns AS c
                        WHERE c.object_id = OBJECT_ID(N'vendor.v_Gaslytics_Pipeline_Flows')
                ) AS a
                    ON a.column_id = e.Ord
            WHERE e.Ord IS NULL
               OR a.column_id IS NULL
               OR a.name <> e.ColumnName
               OR a.TypeName <> e.TypeName
               OR a.max_length <> e.MaxLength;

        IF (@Bad IS NOT NULL)
            BEGIN
                ROLLBACK TRANSACTION;
                SET @Msg = CONCAT(N'H2b swap ROLLED BACK: vendor.v_Gaslytics_Pipeline_Flows would change shape: ', @Bad);
                THROW 51642, @Msg, 1;
            END

        SELECT @ViewsRefreshed = COUNT(*)
            FROM @Views;

        INSERT INTO vendor.Gaslytics_Pipeline_Flows_BuildEvent (EventName, Detail)
            VALUES ('SWAP', CONCAT(N'V1 -> Gaslytics_Pipeline_Flows_Old; _New -> Gaslytics_Pipeline_Flows; ', @PermsOld,
                                   N' permission(s) re-issued; ', @ViewsRefreshed, N' view(s) refreshed.'));

        COMMIT TRANSACTION;

        PRINT N'H2b step 2: swap committed.';
    END
GO

-- -------------------------------------------------------------------------------------
-- Gate: the legacy proc below writes IsDLP / update_timestamp, which only the rebuilt V1
-- has. Do not patch it unless the swap is in place.
-- -------------------------------------------------------------------------------------
SET LOCK_TIMEOUT -1;

IF (COL_LENGTH(N'vendor.Gaslytics_Pipeline_Flows', N'IsDLP') IS NULL
    OR OBJECT_ID(N'vendor.Gaslytics_Pipeline_Flows_Old', N'U') IS NULL)
    BEGIN
        IF (APPLOCK_MODE(N'public', N'Mako.vendor.Gaslytics_Pipeline_Flows.Build', N'Session') <> N'NoLock')
            BEGIN
                EXEC sp_releaseapplock @Resource = N'Mako.vendor.Gaslytics_Pipeline_Flows.Build', @LockOwner = 'Session';
            END

        RAISERROR(N'H2b: the swap is not in place; the legacy proc was NOT patched.', 16, 1);
        SET NOEXEC ON;
    END
GO

-- -------------------------------------------------------------------------------------
-- 3. P8 patch of staging.usp_API_Gaslytics_Pipeline_Flows_Process_V2.
-- Body: production's definition captured 2026-12-16 (sys.sql_modules), kept in its
-- original layout so it diffs against the capture. Changed lines are marked "DLP".
-- -------------------------------------------------------------------------------------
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
				-- DLP 2026-12-16 (Gaslytics H2b): pipelineId added - the G2 key. Without it two
				-- real rows of point 34633 (pipelines 1 and 108) collapsed into one (D11).
				ROW_NUMBER() OVER (PARTITION BY flowDate, dateFrequency, nominationCycle, pipelineId, componentPointId, locationTypeCode ORDER BY Id DESC) RN
				FROM staging.API_Gaslytics_Pipeline_Flows
				WHERE	API_Log_Id = @API_Log_Id

			DELETE FROM #Gaslytics_Pipeline_Flows
				WHERE RN > 1

			-- Created by GitHub Copilot in SSMS - review carefully before executing
			-- DLP 2026-12-16 (Gaslytics H2b, design P8): target is the rebuilt V1 (V2 is retired),
			-- matched on the G2 key; rows written here are marked IsDLP = 0. dlp_last_update
			-- is deliberately left alone, so Mako.DLP.merge_gaslytics resumes correctly.
			MERGE INTO vendor.Gaslytics_Pipeline_Flows WITH (HOLDLOCK) AS tgt
			USING #Gaslytics_Pipeline_Flows AS src
				ON  tgt.flowDate         = src.flowDate
				AND tgt.dateFrequency    = src.dateFrequency
				AND tgt.nominationCycle  = src.nominationCycle
				AND tgt.pipelineId       = src.pipelineId		-- DLP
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
					tgt.bestAvailable           = src.bestAvailable,
					tgt.update_timestamp        = GETDATE(),		-- DLP
					tgt.IsDLP                   = 0					-- DLP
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
					scheduledVolume, utilization, bestAvailable,
					IsDLP											-- DLP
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
					src.scheduledVolume, src.utilization, src.bestAvailable,
					0												-- DLP: IsDLP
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
GO

-- -------------------------------------------------------------------------------------
-- Release the build lock and report.
-- -------------------------------------------------------------------------------------
SET NOCOUNT ON;

IF (APPLOCK_MODE(N'public', N'Mako.vendor.Gaslytics_Pipeline_Flows.Build', N'Session') <> N'NoLock')
    BEGIN
        EXEC sp_releaseapplock @Resource = N'Mako.vendor.Gaslytics_Pipeline_Flows.Build', @LockOwner = 'Session';
    END

SELECT OBJECT_NAME(kc.parent_object_id) AS TableName, kc.name AS PrimaryKey
    FROM sys.key_constraints AS kc
    WHERE kc.type = 'PK'
      AND kc.parent_object_id IN (OBJECT_ID(N'vendor.Gaslytics_Pipeline_Flows'), OBJECT_ID(N'vendor.Gaslytics_Pipeline_Flows_Old'));

SELECT OBJECT_NAME(p.major_id) AS TableName, dp.name AS Grantee, p.permission_name, p.state_desc
    FROM sys.database_permissions AS p
        JOIN sys.database_principals AS dp
            ON dp.principal_id = p.grantee_principal_id
    WHERE p.class = 1
      AND p.major_id IN (OBJECT_ID(N'vendor.Gaslytics_Pipeline_Flows'), OBJECT_ID(N'vendor.Gaslytics_Pipeline_Flows_Old'))
    ORDER BY TableName, Grantee, p.permission_name;
GO

SET NOEXEC OFF;
GO
