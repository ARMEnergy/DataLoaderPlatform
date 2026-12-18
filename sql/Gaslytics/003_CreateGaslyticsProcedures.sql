USE [Gaslytics];
GO

-- =====================================================================================
-- Gaslytics 003 - stored procedures
--
-- WHERE IT RUNS    ARMH-OPSDB01 (DEV first) / database Gaslytics.
-- WHAT IT CHANGES  CREATE OR ALTER of (all in [arm]):
--                    usp_Stage_<T>        stage one page under a LoadToken (P1)
--                    usp_Apply_<T>        make the scope's live rows equal the staged rows,
--                                         with the shrink guard (§6.3)
--                    usp_Discard_<T>Stage drop a token's stage rows
--                    usp_ReserveApiRequest the request ledger (P3)
--                    usp_ValidateLoad     bounded post-run checks (§7.4)
--                    usp_ValidateIntegrity full-history checks, on demand only
--                  for <T> in PipelineFlows, MarketBalances, DemandForecast.
-- ORDER (§9)       Step 2, after 001 and 002.
-- RE-RUNNABLE      CREATE OR ALTER throughout; permissions are kept.
-- REVERT           Re-run the previous version of this file, or 999 to drop everything.
--
-- Error numbers the loader relies on (CODER: the stage writer maps these):
--   51600  invalid parameter                         -> fail the unit, discard the stage
--   51601  staged rows <> @ExpectedRows              -> fail the unit, discard the stage
--   51602  a staged row lies outside the scope       -> fail the unit, discard the stage
--   51603  SHRINK GUARD tripped (nothing changed)    -> fail the unit, KEEP the stage
--                                                      (recorded in arm.StageHold)
--   51604  the apply lock was not granted in 120 s   -> fail the unit, discard the stage
--
-- Result shapes:
--   usp_Stage_<T>          one row: StagedRows INT
--   usp_Apply_<T>          one row: Inserted INT, Updated INT, Tombstoned INT
--                          (a revive counts as Updated; only CHANGES are counted, so a
--                          healthy re-read reports 0, 0, 0)
--   usp_Discard_<T>Stage   one row: DiscardedRows INT
--   usp_ValidateLoad / usp_ValidateIntegrity: rows of (Severity, Check, Detail)
-- =====================================================================================

-- =====================================================================================
-- pipeline-flows
-- =====================================================================================

-- -------------------------------------------------------------------------------------
-- arm.usp_Stage_PipelineFlows - insert one page (<= 10,000 rows) under @LoadToken.
-- Sweeps stage rows older than @StaleStageHours first (tokens a crashed run never applied
-- or discarded, and shrink-guard tokens kept for diagnosis).
-- -------------------------------------------------------------------------------------
CREATE OR ALTER PROCEDURE arm.usp_Stage_PipelineFlows
    @LoadToken       UNIQUEIDENTIFIER,
    @Records         arm.PipelineFlows_Type READONLY,
    @StaleStageHours INT = 24
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @Staged INT;

    IF (@LoadToken IS NULL)
        BEGIN
            THROW 51600, N'arm.usp_Stage_PipelineFlows: @LoadToken is required.', 1;
        END

    IF (@StaleStageHours IS NULL OR @StaleStageHours < 1)
        BEGIN
            SET @StaleStageHours = 24;
        END

    DELETE FROM arm.PipelineFlows_Stage
        WHERE StagedAt < DATEADD(HOUR, -@StaleStageHours, SYSUTCDATETIME())
          AND LoadToken <> @LoadToken;

    INSERT INTO arm.PipelineFlows_Stage
    (
        LoadToken, FlowDate, DateFrequency, NominationCycle, PipelineId, ComponentPointId, LocationTypeCode,
        LastModifiedAt, DateFrequencyDesc, LegacyPointLogicPointId, LegacyPointLogicLciId, LegacyBentekPointId,
        ComponentCreateDate, PipelineOperatorId, PipelineOperatorName, PipelineName, PointName,
        MeterTypePrimary, MeterTypeIdPrimary, MeterTypeIdSecondary, MeterTypeSecondary,
        LocationDescription, LocationTypeId, FlowDirection, FlowDirectionCode, FlowDirectionId,
        Zone, CompanyId, ConnectingParty, LocProp, PointIsActive,
        Domain, DomainId, RegionId, Region, SubregionId, Subregion, StateId, State, CountyId, County,
        ProducingArea, ProducingAreaId, Latitude, Longitude, DesignCapacity, Uom,
        OperationalCapacity, ScheduledVolume, Utilization, BestAvailable
    )
        SELECT @LoadToken, r.FlowDate, r.DateFrequency, r.NominationCycle, r.PipelineId, r.ComponentPointId, r.LocationTypeCode,
               r.LastModifiedAt, r.DateFrequencyDesc, r.LegacyPointLogicPointId, r.LegacyPointLogicLciId, r.LegacyBentekPointId,
               r.ComponentCreateDate, r.PipelineOperatorId, r.PipelineOperatorName, r.PipelineName, r.PointName,
               r.MeterTypePrimary, r.MeterTypeIdPrimary, r.MeterTypeIdSecondary, r.MeterTypeSecondary,
               r.LocationDescription, r.LocationTypeId, r.FlowDirection, r.FlowDirectionCode, r.FlowDirectionId,
               r.Zone, r.CompanyId, r.ConnectingParty, r.LocProp, r.PointIsActive,
               r.Domain, r.DomainId, r.RegionId, r.Region, r.SubregionId, r.Subregion, r.StateId, r.State, r.CountyId, r.County,
               r.ProducingArea, r.ProducingAreaId, r.Latitude, r.Longitude, r.DesignCapacity, r.Uom,
               r.OperationalCapacity, r.ScheduledVolume, r.Utilization, r.BestAvailable
            FROM @Records AS r;

    SET @Staged = @@ROWCOUNT;

    SELECT @Staged AS StagedRows;
END
GO

-- -------------------------------------------------------------------------------------
-- arm.usp_Apply_PipelineFlows - one transaction, XACT_ABORT ON (design §6.3).
--
-- Scope: FlowDate in [@FlowDateFrom, @FlowDateTo] (NULL To = open-ended), one
-- @DateFrequency, and one @LocationTypeCode or all (NULL). Day units pass From = To and
-- LocationTypeCode NULL; the THR warm tier passes a range and N'THR'; Far future passes an
-- open range with @ShrinkExempt = 1.
--
--   1. Preconditions: staged rows for the token = @ExpectedRows, all inside the scope.
--   2. Shrink guard (unless @ShrinkExempt): S = live rows in scope, N = staged rows,
--      Del = live keys not staged. N = 0 AND S > 0, or Del > @MaxDeleteFraction x S, rolls
--      back, records arm.StageHold and raises 51603 - a vendor glitch or a day that rolled
--      out of the vendor window fails loudly instead of tombstoning history.
--   3. Tombstone live keys not staged; update (and revive) staged keys whose non-key values
--      differ, or that were tombstoned; insert new keys. LastModifiedAt is EXCLUDED from the
--      comparison (the vendor re-stamps without changing anything, API §3.7) but is written
--      whenever a row is. Strings compare under Latin1_General_BIN2, so a case-only vendor
--      change is a change ("stored as published"). Identical rows are not touched, so
--      ModifiedAtUtc means "changed" - the Mako merge's contract.
--   4. Delete the token's stage rows; return Inserted, Updated, Tombstoned.
--
-- Applies to this table are serialised by a transaction-owned applock, so concurrent units
-- on disjoint scopes cannot deadlock on lock escalation.
-- -------------------------------------------------------------------------------------
CREATE OR ALTER PROCEDURE arm.usp_Apply_PipelineFlows
    @LoadToken         UNIQUEIDENTIFIER,
    @FlowDateFrom      DATE,
    @FlowDateTo        DATE         = NULL,   -- NULL = open-ended
    @DateFrequency     NVARCHAR(16),
    @LocationTypeCode  NVARCHAR(8)  = NULL,   -- NULL = every location type
    @ExpectedRows      INT,
    @MaxDeleteFraction DECIMAL(9,6) = 0.01,
    @ShrinkExempt      BIT          = 0
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @To         DATE          = ISNULL(@FlowDateTo, '9999-12-31'),
            @Now        DATETIME2(3)  = SYSUTCDATETIME(),
            @Staged     INT,
            @Live       INT,
            @Del        INT,
            @Inserted   INT           = 0,
            @Updated    INT           = 0,
            @Tombstoned INT           = 0,
            @Lock       INT,
            @Scope      NVARCHAR(400),
            @Msg        NVARCHAR(2048);

    IF (@LoadToken IS NULL
        OR @FlowDateFrom IS NULL
        OR @DateFrequency IS NULL
        OR @ExpectedRows IS NULL
        OR @ExpectedRows < 0
        OR @MaxDeleteFraction IS NULL
        OR @MaxDeleteFraction < 0
        OR @MaxDeleteFraction > 1
        OR @To < @FlowDateFrom)
        BEGIN
            THROW 51600, N'arm.usp_Apply_PipelineFlows: invalid parameters (token, FlowDateFrom, DateFrequency and ExpectedRows are required; 0 <= MaxDeleteFraction <= 1; FlowDateTo >= FlowDateFrom).', 1;
        END

    SET @ShrinkExempt = ISNULL(@ShrinkExempt, 0);
    SET @Scope = CONCAT(N'FlowDate ', CONVERT(CHAR(10), @FlowDateFrom, 23), N'..',
                        ISNULL(CONVERT(CHAR(10), @FlowDateTo, 23), N'open'),
                        N', DateFrequency ', @DateFrequency,
                        N', LocationTypeCode ', ISNULL(N'''' + @LocationTypeCode + N'''', N'(all)'));

    BEGIN TRANSACTION;

    EXEC @Lock = sp_getapplock @Resource = N'Gaslytics.arm.PipelineFlows.Apply', @LockMode = 'Exclusive',
                               @LockOwner = 'Transaction', @LockTimeout = 120000;

    IF (@Lock < 0)
        BEGIN
            ROLLBACK TRANSACTION;
            THROW 51604, N'arm.usp_Apply_PipelineFlows: the apply lock was not granted within 120 s. Nothing changed.', 1;
        END

    -- 1. Preconditions ------------------------------------------------------------------
    SELECT @Staged = COUNT(*)
        FROM arm.PipelineFlows_Stage
        WHERE LoadToken = @LoadToken;

    IF (@Staged <> @ExpectedRows)
        BEGIN
            ROLLBACK TRANSACTION;
            SET @Msg = CONCAT(N'arm.usp_Apply_PipelineFlows: ', @Staged, N' row(s) staged for token ', @LoadToken,
                              N' but ', @ExpectedRows, N' expected (', @Scope, N'). Nothing changed.');
            THROW 51601, @Msg, 1;
        END

    IF (EXISTS (
            SELECT 1
                FROM arm.PipelineFlows_Stage AS s
                WHERE s.LoadToken = @LoadToken
                  AND (   s.FlowDate < @FlowDateFrom
                       OR s.FlowDate > @To
                       OR s.DateFrequency <> @DateFrequency
                       OR (@LocationTypeCode IS NOT NULL AND s.LocationTypeCode <> @LocationTypeCode))
        ))
        BEGIN
            ROLLBACK TRANSACTION;
            SET @Msg = CONCAT(N'arm.usp_Apply_PipelineFlows: a staged row lies outside the scope (', @Scope, N'). Nothing changed.');
            THROW 51602, @Msg, 1;
        END

    -- 2. Shrink guard ---------------------------------------------------------------------
    SELECT @Live = COUNT(*)
        FROM arm.PipelineFlows AS t
        WHERE t.FlowDate BETWEEN @FlowDateFrom AND @To
          AND t.DateFrequency = @DateFrequency
          AND (@LocationTypeCode IS NULL OR t.LocationTypeCode = @LocationTypeCode)
          AND t.IsDeleted = 0;

    SELECT @Del = COUNT(*)
        FROM arm.PipelineFlows AS t
        WHERE t.FlowDate BETWEEN @FlowDateFrom AND @To
          AND t.DateFrequency = @DateFrequency
          AND (@LocationTypeCode IS NULL OR t.LocationTypeCode = @LocationTypeCode)
          AND t.IsDeleted = 0
          AND NOT EXISTS (
                SELECT 1
                    FROM arm.PipelineFlows_Stage AS s
                    WHERE s.LoadToken = @LoadToken
                      AND s.FlowDate = t.FlowDate
                      AND s.DateFrequency = t.DateFrequency
                      AND s.NominationCycle = t.NominationCycle
                      AND s.PipelineId = t.PipelineId
                      AND s.ComponentPointId = t.ComponentPointId
                      AND s.LocationTypeCode = t.LocationTypeCode
              );

    IF (@ShrinkExempt = 0
        AND (   (@Staged = 0 AND @Live > 0)
             OR CAST(@Del AS DECIMAL(19,6)) > @MaxDeleteFraction * @Live))
        BEGIN
            ROLLBACK TRANSACTION;

            IF (NOT EXISTS (
                    SELECT 1
                        FROM arm.StageHold
                        WHERE LoadToken = @LoadToken
                ))
                BEGIN
                    INSERT INTO arm.StageHold (LoadToken, TableName, Scope, LiveRows, StagedRows, DeleteRows, MaxDeleteFraction)
                        VALUES (@LoadToken, N'arm.PipelineFlows', @Scope, @Live, @Staged, @Del, @MaxDeleteFraction);
                END

            SET @Msg = CONCAT(N'arm.usp_Apply_PipelineFlows: SHRINK GUARD (', @Scope, N'): S=', @Live, N' live, N=', @Staged,
                              N' staged, Del=', @Del, N' would be tombstoned (max ', @MaxDeleteFraction,
                              N' x S). Nothing changed; stage token ', @LoadToken, N' kept for diagnosis.');
            THROW 51603, @Msg, 1;
        END

    -- 3a. Tombstone live keys the read no longer returned ---------------------------------
    UPDATE t
        SET t.IsDeleted = 1,
            t.ModifiedAtUtc = @Now
        FROM arm.PipelineFlows AS t
        WHERE t.FlowDate BETWEEN @FlowDateFrom AND @To
          AND t.DateFrequency = @DateFrequency
          AND (@LocationTypeCode IS NULL OR t.LocationTypeCode = @LocationTypeCode)
          AND t.IsDeleted = 0
          AND NOT EXISTS (
                SELECT 1
                    FROM arm.PipelineFlows_Stage AS s
                    WHERE s.LoadToken = @LoadToken
                      AND s.FlowDate = t.FlowDate
                      AND s.DateFrequency = t.DateFrequency
                      AND s.NominationCycle = t.NominationCycle
                      AND s.PipelineId = t.PipelineId
                      AND s.ComponentPointId = t.ComponentPointId
                      AND s.LocationTypeCode = t.LocationTypeCode
              );

    SET @Tombstoned = @@ROWCOUNT;

    -- 3b. Update changed rows; revive tombstoned keys that came back -----------------------
    UPDATE t
        SET t.LastModifiedAt = s.LastModifiedAt,
            t.DateFrequencyDesc = s.DateFrequencyDesc,
            t.LegacyPointLogicPointId = s.LegacyPointLogicPointId,
            t.LegacyPointLogicLciId = s.LegacyPointLogicLciId,
            t.LegacyBentekPointId = s.LegacyBentekPointId,
            t.ComponentCreateDate = s.ComponentCreateDate,
            t.PipelineOperatorId = s.PipelineOperatorId,
            t.PipelineOperatorName = s.PipelineOperatorName,
            t.PipelineName = s.PipelineName,
            t.PointName = s.PointName,
            t.MeterTypePrimary = s.MeterTypePrimary,
            t.MeterTypeIdPrimary = s.MeterTypeIdPrimary,
            t.MeterTypeIdSecondary = s.MeterTypeIdSecondary,
            t.MeterTypeSecondary = s.MeterTypeSecondary,
            t.LocationDescription = s.LocationDescription,
            t.LocationTypeId = s.LocationTypeId,
            t.FlowDirection = s.FlowDirection,
            t.FlowDirectionCode = s.FlowDirectionCode,
            t.FlowDirectionId = s.FlowDirectionId,
            t.Zone = s.Zone,
            t.CompanyId = s.CompanyId,
            t.ConnectingParty = s.ConnectingParty,
            t.LocProp = s.LocProp,
            t.PointIsActive = s.PointIsActive,
            t.Domain = s.Domain,
            t.DomainId = s.DomainId,
            t.RegionId = s.RegionId,
            t.Region = s.Region,
            t.SubregionId = s.SubregionId,
            t.Subregion = s.Subregion,
            t.StateId = s.StateId,
            t.State = s.State,
            t.CountyId = s.CountyId,
            t.County = s.County,
            t.ProducingArea = s.ProducingArea,
            t.ProducingAreaId = s.ProducingAreaId,
            t.Latitude = s.Latitude,
            t.Longitude = s.Longitude,
            t.DesignCapacity = s.DesignCapacity,
            t.Uom = s.Uom,
            t.OperationalCapacity = s.OperationalCapacity,
            t.ScheduledVolume = s.ScheduledVolume,
            t.Utilization = s.Utilization,
            t.BestAvailable = s.BestAvailable,
            t.IsDeleted = 0,
            t.ModifiedAtUtc = @Now
        FROM arm.PipelineFlows AS t
            JOIN arm.PipelineFlows_Stage AS s
                ON  s.FlowDate = t.FlowDate
                AND s.DateFrequency = t.DateFrequency
                AND s.NominationCycle = t.NominationCycle
                AND s.PipelineId = t.PipelineId
                AND s.ComponentPointId = t.ComponentPointId
                AND s.LocationTypeCode = t.LocationTypeCode
        WHERE s.LoadToken = @LoadToken
          AND (   t.IsDeleted = 1
               OR EXISTS (
                    -- EXCEPT treats NULL = NULL, so this is a NULL-safe "values differ". The
                    -- explicit BIN2 on the first branch wins collation precedence.
                    SELECT s.DateFrequencyDesc COLLATE Latin1_General_BIN2, s.LegacyPointLogicPointId,
                           s.LegacyPointLogicLciId COLLATE Latin1_General_BIN2, s.LegacyBentekPointId,
                           s.ComponentCreateDate, s.PipelineOperatorId,
                           s.PipelineOperatorName COLLATE Latin1_General_BIN2, s.PipelineName COLLATE Latin1_General_BIN2,
                           s.PointName COLLATE Latin1_General_BIN2, s.MeterTypePrimary COLLATE Latin1_General_BIN2,
                           s.MeterTypeIdPrimary, s.MeterTypeIdSecondary, s.MeterTypeSecondary COLLATE Latin1_General_BIN2,
                           s.LocationDescription COLLATE Latin1_General_BIN2, s.LocationTypeId,
                           s.FlowDirection COLLATE Latin1_General_BIN2, s.FlowDirectionCode COLLATE Latin1_General_BIN2,
                           s.FlowDirectionId, s.Zone COLLATE Latin1_General_BIN2, s.CompanyId,
                           s.ConnectingParty COLLATE Latin1_General_BIN2, s.LocProp, s.PointIsActive,
                           s.Domain COLLATE Latin1_General_BIN2, s.DomainId, s.RegionId, s.Region COLLATE Latin1_General_BIN2,
                           s.SubregionId, s.Subregion COLLATE Latin1_General_BIN2, s.StateId, s.State COLLATE Latin1_General_BIN2,
                           s.CountyId, s.County COLLATE Latin1_General_BIN2, s.ProducingArea COLLATE Latin1_General_BIN2,
                           s.ProducingAreaId, s.Latitude, s.Longitude, s.DesignCapacity, s.Uom COLLATE Latin1_General_BIN2,
                           s.OperationalCapacity, s.ScheduledVolume, s.Utilization, s.BestAvailable
                    EXCEPT
                    SELECT t.DateFrequencyDesc, t.LegacyPointLogicPointId,
                           t.LegacyPointLogicLciId, t.LegacyBentekPointId,
                           t.ComponentCreateDate, t.PipelineOperatorId,
                           t.PipelineOperatorName, t.PipelineName,
                           t.PointName, t.MeterTypePrimary,
                           t.MeterTypeIdPrimary, t.MeterTypeIdSecondary, t.MeterTypeSecondary,
                           t.LocationDescription, t.LocationTypeId,
                           t.FlowDirection, t.FlowDirectionCode,
                           t.FlowDirectionId, t.Zone, t.CompanyId,
                           t.ConnectingParty, t.LocProp, t.PointIsActive,
                           t.Domain, t.DomainId, t.RegionId, t.Region,
                           t.SubregionId, t.Subregion, t.StateId, t.State,
                           t.CountyId, t.County, t.ProducingArea,
                           t.ProducingAreaId, t.Latitude, t.Longitude, t.DesignCapacity, t.Uom,
                           t.OperationalCapacity, t.ScheduledVolume, t.Utilization, t.BestAvailable
                  ));

    SET @Updated = @@ROWCOUNT;

    -- 3c. Insert new keys --------------------------------------------------------------------
    INSERT INTO arm.PipelineFlows
    (
        FlowDate, DateFrequency, NominationCycle, PipelineId, ComponentPointId, LocationTypeCode,
        LastModifiedAt, DateFrequencyDesc, LegacyPointLogicPointId, LegacyPointLogicLciId, LegacyBentekPointId,
        ComponentCreateDate, PipelineOperatorId, PipelineOperatorName, PipelineName, PointName,
        MeterTypePrimary, MeterTypeIdPrimary, MeterTypeIdSecondary, MeterTypeSecondary,
        LocationDescription, LocationTypeId, FlowDirection, FlowDirectionCode, FlowDirectionId,
        Zone, CompanyId, ConnectingParty, LocProp, PointIsActive,
        Domain, DomainId, RegionId, Region, SubregionId, Subregion, StateId, State, CountyId, County,
        ProducingArea, ProducingAreaId, Latitude, Longitude, DesignCapacity, Uom,
        OperationalCapacity, ScheduledVolume, Utilization, BestAvailable,
        IsDeleted, ModifiedAtUtc, CreatedAtUtc
    )
        SELECT s.FlowDate, s.DateFrequency, s.NominationCycle, s.PipelineId, s.ComponentPointId, s.LocationTypeCode,
               s.LastModifiedAt, s.DateFrequencyDesc, s.LegacyPointLogicPointId, s.LegacyPointLogicLciId, s.LegacyBentekPointId,
               s.ComponentCreateDate, s.PipelineOperatorId, s.PipelineOperatorName, s.PipelineName, s.PointName,
               s.MeterTypePrimary, s.MeterTypeIdPrimary, s.MeterTypeIdSecondary, s.MeterTypeSecondary,
               s.LocationDescription, s.LocationTypeId, s.FlowDirection, s.FlowDirectionCode, s.FlowDirectionId,
               s.Zone, s.CompanyId, s.ConnectingParty, s.LocProp, s.PointIsActive,
               s.Domain, s.DomainId, s.RegionId, s.Region, s.SubregionId, s.Subregion, s.StateId, s.State, s.CountyId, s.County,
               s.ProducingArea, s.ProducingAreaId, s.Latitude, s.Longitude, s.DesignCapacity, s.Uom,
               s.OperationalCapacity, s.ScheduledVolume, s.Utilization, s.BestAvailable,
               0, @Now, @Now
            FROM arm.PipelineFlows_Stage AS s
            WHERE s.LoadToken = @LoadToken
              AND NOT EXISTS (
                    SELECT 1
                        FROM arm.PipelineFlows AS t
                        WHERE t.FlowDate = s.FlowDate
                          AND t.DateFrequency = s.DateFrequency
                          AND t.NominationCycle = s.NominationCycle
                          AND t.PipelineId = s.PipelineId
                          AND t.ComponentPointId = s.ComponentPointId
                          AND t.LocationTypeCode = s.LocationTypeCode
                  );

    SET @Inserted = @@ROWCOUNT;

    -- 4. Finish ------------------------------------------------------------------------------
    DELETE FROM arm.PipelineFlows_Stage
        WHERE LoadToken = @LoadToken;

    COMMIT TRANSACTION;

    SELECT @Inserted AS Inserted, @Updated AS Updated, @Tombstoned AS Tombstoned;
END
GO

CREATE OR ALTER PROCEDURE arm.usp_Discard_PipelineFlowsStage
    @LoadToken UNIQUEIDENTIFIER
AS
BEGIN
    SET NOCOUNT ON;

    DECLARE @Discarded INT;

    DELETE FROM arm.PipelineFlows_Stage
        WHERE LoadToken = @LoadToken;

    SET @Discarded = @@ROWCOUNT;

    SELECT @Discarded AS DiscardedRows;
END
GO

-- =====================================================================================
-- market-balances-data
-- =====================================================================================

CREATE OR ALTER PROCEDURE arm.usp_Stage_MarketBalances
    @LoadToken       UNIQUEIDENTIFIER,
    @Records         arm.MarketBalances_Type READONLY,
    @StaleStageHours INT = 24
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @Staged INT;

    IF (@LoadToken IS NULL)
        BEGIN
            THROW 51600, N'arm.usp_Stage_MarketBalances: @LoadToken is required.', 1;
        END

    IF (@StaleStageHours IS NULL OR @StaleStageHours < 1)
        BEGIN
            SET @StaleStageHours = 24;
        END

    DELETE FROM arm.MarketBalances_Stage
        WHERE StagedAt < DATEADD(HOUR, -@StaleStageHours, SYSUTCDATETIME())
          AND LoadToken <> @LoadToken;

    INSERT INTO arm.MarketBalances_Stage
    (
        LoadToken, FlowDate, DateFrequency, GeographyPovId, Concept, Category, RowOrderRanking,
        LastModifiedAt, DateFrequencyDesc, Domain, DomainId, Region, RegionId, Subregion, SubregionId,
        GeographyType, GeographyPov, ModelId, Uom, Value
    )
        SELECT @LoadToken, r.FlowDate, r.DateFrequency, r.GeographyPovId, r.Concept, r.Category, r.RowOrderRanking,
               r.LastModifiedAt, r.DateFrequencyDesc, r.Domain, r.DomainId, r.Region, r.RegionId, r.Subregion, r.SubregionId,
               r.GeographyType, r.GeographyPov, r.ModelId, r.Uom, r.Value
            FROM @Records AS r;

    SET @Staged = @@ROWCOUNT;

    SELECT @Staged AS StagedRows;
END
GO

-- -------------------------------------------------------------------------------------
-- arm.usp_Apply_MarketBalances - same contract as arm.usp_Apply_PipelineFlows (§6.3).
-- Scope: FlowDate in [@FlowDateFrom, @FlowDateTo] (NULL To = open-ended, the Recent tier)
-- and one @DateFrequency.
-- -------------------------------------------------------------------------------------
CREATE OR ALTER PROCEDURE arm.usp_Apply_MarketBalances
    @LoadToken         UNIQUEIDENTIFIER,
    @FlowDateFrom      DATE,
    @FlowDateTo        DATE         = NULL,   -- NULL = open-ended
    @DateFrequency     NVARCHAR(16),
    @ExpectedRows      INT,
    @MaxDeleteFraction DECIMAL(9,6) = 0.01,
    @ShrinkExempt      BIT          = 0
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @To         DATE          = ISNULL(@FlowDateTo, '9999-12-31'),
            @Now        DATETIME2(3)  = SYSUTCDATETIME(),
            @Staged     INT,
            @Live       INT,
            @Del        INT,
            @Inserted   INT           = 0,
            @Updated    INT           = 0,
            @Tombstoned INT           = 0,
            @Lock       INT,
            @Scope      NVARCHAR(400),
            @Msg        NVARCHAR(2048);

    IF (@LoadToken IS NULL
        OR @FlowDateFrom IS NULL
        OR @DateFrequency IS NULL
        OR @ExpectedRows IS NULL
        OR @ExpectedRows < 0
        OR @MaxDeleteFraction IS NULL
        OR @MaxDeleteFraction < 0
        OR @MaxDeleteFraction > 1
        OR @To < @FlowDateFrom)
        BEGIN
            THROW 51600, N'arm.usp_Apply_MarketBalances: invalid parameters (token, FlowDateFrom, DateFrequency and ExpectedRows are required; 0 <= MaxDeleteFraction <= 1; FlowDateTo >= FlowDateFrom).', 1;
        END

    SET @ShrinkExempt = ISNULL(@ShrinkExempt, 0);
    SET @Scope = CONCAT(N'FlowDate ', CONVERT(CHAR(10), @FlowDateFrom, 23), N'..',
                        ISNULL(CONVERT(CHAR(10), @FlowDateTo, 23), N'open'),
                        N', DateFrequency ', @DateFrequency);

    BEGIN TRANSACTION;

    EXEC @Lock = sp_getapplock @Resource = N'Gaslytics.arm.MarketBalances.Apply', @LockMode = 'Exclusive',
                               @LockOwner = 'Transaction', @LockTimeout = 120000;

    IF (@Lock < 0)
        BEGIN
            ROLLBACK TRANSACTION;
            THROW 51604, N'arm.usp_Apply_MarketBalances: the apply lock was not granted within 120 s. Nothing changed.', 1;
        END

    -- 1. Preconditions ------------------------------------------------------------------
    SELECT @Staged = COUNT(*)
        FROM arm.MarketBalances_Stage
        WHERE LoadToken = @LoadToken;

    IF (@Staged <> @ExpectedRows)
        BEGIN
            ROLLBACK TRANSACTION;
            SET @Msg = CONCAT(N'arm.usp_Apply_MarketBalances: ', @Staged, N' row(s) staged for token ', @LoadToken,
                              N' but ', @ExpectedRows, N' expected (', @Scope, N'). Nothing changed.');
            THROW 51601, @Msg, 1;
        END

    IF (EXISTS (
            SELECT 1
                FROM arm.MarketBalances_Stage AS s
                WHERE s.LoadToken = @LoadToken
                  AND (   s.FlowDate < @FlowDateFrom
                       OR s.FlowDate > @To
                       OR s.DateFrequency <> @DateFrequency)
        ))
        BEGIN
            ROLLBACK TRANSACTION;
            SET @Msg = CONCAT(N'arm.usp_Apply_MarketBalances: a staged row lies outside the scope (', @Scope, N'). Nothing changed.');
            THROW 51602, @Msg, 1;
        END

    -- 2. Shrink guard ---------------------------------------------------------------------
    SELECT @Live = COUNT(*)
        FROM arm.MarketBalances AS t
        WHERE t.FlowDate BETWEEN @FlowDateFrom AND @To
          AND t.DateFrequency = @DateFrequency
          AND t.IsDeleted = 0;

    SELECT @Del = COUNT(*)
        FROM arm.MarketBalances AS t
        WHERE t.FlowDate BETWEEN @FlowDateFrom AND @To
          AND t.DateFrequency = @DateFrequency
          AND t.IsDeleted = 0
          AND NOT EXISTS (
                SELECT 1
                    FROM arm.MarketBalances_Stage AS s
                    WHERE s.LoadToken = @LoadToken
                      AND s.FlowDate = t.FlowDate
                      AND s.DateFrequency = t.DateFrequency
                      AND s.GeographyPovId = t.GeographyPovId
                      AND s.Concept = t.Concept
                      AND s.Category = t.Category
                      AND s.RowOrderRanking = t.RowOrderRanking
              );

    IF (@ShrinkExempt = 0
        AND (   (@Staged = 0 AND @Live > 0)
             OR CAST(@Del AS DECIMAL(19,6)) > @MaxDeleteFraction * @Live))
        BEGIN
            ROLLBACK TRANSACTION;

            IF (NOT EXISTS (
                    SELECT 1
                        FROM arm.StageHold
                        WHERE LoadToken = @LoadToken
                ))
                BEGIN
                    INSERT INTO arm.StageHold (LoadToken, TableName, Scope, LiveRows, StagedRows, DeleteRows, MaxDeleteFraction)
                        VALUES (@LoadToken, N'arm.MarketBalances', @Scope, @Live, @Staged, @Del, @MaxDeleteFraction);
                END

            SET @Msg = CONCAT(N'arm.usp_Apply_MarketBalances: SHRINK GUARD (', @Scope, N'): S=', @Live, N' live, N=', @Staged,
                              N' staged, Del=', @Del, N' would be tombstoned (max ', @MaxDeleteFraction,
                              N' x S). Nothing changed; stage token ', @LoadToken, N' kept for diagnosis.');
            THROW 51603, @Msg, 1;
        END

    -- 3a. Tombstone -------------------------------------------------------------------------
    UPDATE t
        SET t.IsDeleted = 1,
            t.ModifiedAtUtc = @Now
        FROM arm.MarketBalances AS t
        WHERE t.FlowDate BETWEEN @FlowDateFrom AND @To
          AND t.DateFrequency = @DateFrequency
          AND t.IsDeleted = 0
          AND NOT EXISTS (
                SELECT 1
                    FROM arm.MarketBalances_Stage AS s
                    WHERE s.LoadToken = @LoadToken
                      AND s.FlowDate = t.FlowDate
                      AND s.DateFrequency = t.DateFrequency
                      AND s.GeographyPovId = t.GeographyPovId
                      AND s.Concept = t.Concept
                      AND s.Category = t.Category
                      AND s.RowOrderRanking = t.RowOrderRanking
              );

    SET @Tombstoned = @@ROWCOUNT;

    -- 3b. Update / revive -------------------------------------------------------------------
    UPDATE t
        SET t.LastModifiedAt = s.LastModifiedAt,
            t.DateFrequencyDesc = s.DateFrequencyDesc,
            t.Domain = s.Domain,
            t.DomainId = s.DomainId,
            t.Region = s.Region,
            t.RegionId = s.RegionId,
            t.Subregion = s.Subregion,
            t.SubregionId = s.SubregionId,
            t.GeographyType = s.GeographyType,
            t.GeographyPov = s.GeographyPov,
            t.ModelId = s.ModelId,
            t.Uom = s.Uom,
            t.Value = s.Value,
            t.IsDeleted = 0,
            t.ModifiedAtUtc = @Now
        FROM arm.MarketBalances AS t
            JOIN arm.MarketBalances_Stage AS s
                ON  s.FlowDate = t.FlowDate
                AND s.DateFrequency = t.DateFrequency
                AND s.GeographyPovId = t.GeographyPovId
                AND s.Concept = t.Concept
                AND s.Category = t.Category
                AND s.RowOrderRanking = t.RowOrderRanking
        WHERE s.LoadToken = @LoadToken
          AND (   t.IsDeleted = 1
               OR EXISTS (
                    SELECT s.DateFrequencyDesc COLLATE Latin1_General_BIN2,
                           s.Domain COLLATE Latin1_General_BIN2, s.DomainId,
                           s.Region COLLATE Latin1_General_BIN2, s.RegionId,
                           s.Subregion COLLATE Latin1_General_BIN2, s.SubregionId,
                           s.GeographyType COLLATE Latin1_General_BIN2, s.GeographyPov COLLATE Latin1_General_BIN2,
                           s.ModelId COLLATE Latin1_General_BIN2, s.Uom COLLATE Latin1_General_BIN2, s.Value
                    EXCEPT
                    SELECT t.DateFrequencyDesc,
                           t.Domain, t.DomainId,
                           t.Region, t.RegionId,
                           t.Subregion, t.SubregionId,
                           t.GeographyType, t.GeographyPov,
                           t.ModelId, t.Uom, t.Value
                  ));

    SET @Updated = @@ROWCOUNT;

    -- 3c. Insert ------------------------------------------------------------------------------
    INSERT INTO arm.MarketBalances
    (
        FlowDate, DateFrequency, GeographyPovId, Concept, Category, RowOrderRanking,
        LastModifiedAt, DateFrequencyDesc, Domain, DomainId, Region, RegionId, Subregion, SubregionId,
        GeographyType, GeographyPov, ModelId, Uom, Value,
        IsDeleted, ModifiedAtUtc, CreatedAtUtc
    )
        SELECT s.FlowDate, s.DateFrequency, s.GeographyPovId, s.Concept, s.Category, s.RowOrderRanking,
               s.LastModifiedAt, s.DateFrequencyDesc, s.Domain, s.DomainId, s.Region, s.RegionId, s.Subregion, s.SubregionId,
               s.GeographyType, s.GeographyPov, s.ModelId, s.Uom, s.Value,
               0, @Now, @Now
            FROM arm.MarketBalances_Stage AS s
            WHERE s.LoadToken = @LoadToken
              AND NOT EXISTS (
                    SELECT 1
                        FROM arm.MarketBalances AS t
                        WHERE t.FlowDate = s.FlowDate
                          AND t.DateFrequency = s.DateFrequency
                          AND t.GeographyPovId = s.GeographyPovId
                          AND t.Concept = s.Concept
                          AND t.Category = s.Category
                          AND t.RowOrderRanking = s.RowOrderRanking
                  );

    SET @Inserted = @@ROWCOUNT;

    -- 4. Finish ------------------------------------------------------------------------------
    DELETE FROM arm.MarketBalances_Stage
        WHERE LoadToken = @LoadToken;

    COMMIT TRANSACTION;

    SELECT @Inserted AS Inserted, @Updated AS Updated, @Tombstoned AS Tombstoned;
END
GO

CREATE OR ALTER PROCEDURE arm.usp_Discard_MarketBalancesStage
    @LoadToken UNIQUEIDENTIFIER
AS
BEGIN
    SET NOCOUNT ON;

    DECLARE @Discarded INT;

    DELETE FROM arm.MarketBalances_Stage
        WHERE LoadToken = @LoadToken;

    SET @Discarded = @@ROWCOUNT;

    SELECT @Discarded AS DiscardedRows;
END
GO

-- =====================================================================================
-- modeled-demand-forecast
-- =====================================================================================

CREATE OR ALTER PROCEDURE arm.usp_Stage_DemandForecast
    @LoadToken       UNIQUEIDENTIFIER,
    @Records         arm.DemandForecast_Type READONLY,
    @StaleStageHours INT = 24
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @Staged INT;

    IF (@LoadToken IS NULL)
        BEGIN
            THROW 51600, N'arm.usp_Stage_DemandForecast: @LoadToken is required.', 1;
        END

    IF (@StaleStageHours IS NULL OR @StaleStageHours < 1)
        BEGIN
            SET @StaleStageHours = 24;
        END

    DELETE FROM arm.DemandForecast_Stage
        WHERE StagedAt < DATEADD(HOUR, -@StaleStageHours, SYSUTCDATETIME())
          AND LoadToken <> @LoadToken;

    INSERT INTO arm.DemandForecast_Stage
    (
        LoadToken, ForecastDate, FlowDate, ModelId,
        LastModifiedAt, DateFrequency, DateFrequencyDesc, ModelType, ModelTypeId, MarketType, MarketTypeId,
        FunctionType, FunctionTypeId, PointOfView, Domain, DomainId, Region, RegionId, Subregion, SubregionId,
        Uom, Volume
    )
        SELECT @LoadToken, r.ForecastDate, r.FlowDate, r.ModelId,
               r.LastModifiedAt, r.DateFrequency, r.DateFrequencyDesc, r.ModelType, r.ModelTypeId, r.MarketType, r.MarketTypeId,
               r.FunctionType, r.FunctionTypeId, r.PointOfView, r.Domain, r.DomainId, r.Region, r.RegionId, r.Subregion, r.SubregionId,
               r.Uom, r.Volume
            FROM @Records AS r;

    SET @Staged = @@ROWCOUNT;

    SELECT @Staged AS StagedRows;
END
GO

-- -------------------------------------------------------------------------------------
-- arm.usp_Apply_DemandForecast - same contract as arm.usp_Apply_PipelineFlows (§6.3).
-- Scope: one vintage, ForecastDate = @ForecastDate (the forecastDate the rows carry, §4.3).
-- -------------------------------------------------------------------------------------
CREATE OR ALTER PROCEDURE arm.usp_Apply_DemandForecast
    @LoadToken         UNIQUEIDENTIFIER,
    @ForecastDate      DATE,
    @ExpectedRows      INT,
    @MaxDeleteFraction DECIMAL(9,6) = 0.01,
    @ShrinkExempt      BIT          = 0
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @Now        DATETIME2(3)  = SYSUTCDATETIME(),
            @Staged     INT,
            @Live       INT,
            @Del        INT,
            @Inserted   INT           = 0,
            @Updated    INT           = 0,
            @Tombstoned INT           = 0,
            @Lock       INT,
            @Scope      NVARCHAR(400),
            @Msg        NVARCHAR(2048);

    IF (@LoadToken IS NULL
        OR @ForecastDate IS NULL
        OR @ExpectedRows IS NULL
        OR @ExpectedRows < 0
        OR @MaxDeleteFraction IS NULL
        OR @MaxDeleteFraction < 0
        OR @MaxDeleteFraction > 1)
        BEGIN
            THROW 51600, N'arm.usp_Apply_DemandForecast: invalid parameters (token, ForecastDate and ExpectedRows are required; 0 <= MaxDeleteFraction <= 1).', 1;
        END

    SET @ShrinkExempt = ISNULL(@ShrinkExempt, 0);
    SET @Scope = CONCAT(N'ForecastDate ', CONVERT(CHAR(10), @ForecastDate, 23));

    BEGIN TRANSACTION;

    EXEC @Lock = sp_getapplock @Resource = N'Gaslytics.arm.DemandForecast.Apply', @LockMode = 'Exclusive',
                               @LockOwner = 'Transaction', @LockTimeout = 120000;

    IF (@Lock < 0)
        BEGIN
            ROLLBACK TRANSACTION;
            THROW 51604, N'arm.usp_Apply_DemandForecast: the apply lock was not granted within 120 s. Nothing changed.', 1;
        END

    -- 1. Preconditions ------------------------------------------------------------------
    SELECT @Staged = COUNT(*)
        FROM arm.DemandForecast_Stage
        WHERE LoadToken = @LoadToken;

    IF (@Staged <> @ExpectedRows)
        BEGIN
            ROLLBACK TRANSACTION;
            SET @Msg = CONCAT(N'arm.usp_Apply_DemandForecast: ', @Staged, N' row(s) staged for token ', @LoadToken,
                              N' but ', @ExpectedRows, N' expected (', @Scope, N'). Nothing changed.');
            THROW 51601, @Msg, 1;
        END

    IF (EXISTS (
            SELECT 1
                FROM arm.DemandForecast_Stage AS s
                WHERE s.LoadToken = @LoadToken
                  AND s.ForecastDate <> @ForecastDate
        ))
        BEGIN
            ROLLBACK TRANSACTION;
            SET @Msg = CONCAT(N'arm.usp_Apply_DemandForecast: a staged row carries a forecastDate other than the vintage (', @Scope, N'). Nothing changed.');
            THROW 51602, @Msg, 1;
        END

    -- 2. Shrink guard ---------------------------------------------------------------------
    SELECT @Live = COUNT(*)
        FROM arm.DemandForecast AS t
        WHERE t.ForecastDate = @ForecastDate
          AND t.IsDeleted = 0;

    SELECT @Del = COUNT(*)
        FROM arm.DemandForecast AS t
        WHERE t.ForecastDate = @ForecastDate
          AND t.IsDeleted = 0
          AND NOT EXISTS (
                SELECT 1
                    FROM arm.DemandForecast_Stage AS s
                    WHERE s.LoadToken = @LoadToken
                      AND s.ForecastDate = t.ForecastDate
                      AND s.FlowDate = t.FlowDate
                      AND s.ModelId = t.ModelId
              );

    IF (@ShrinkExempt = 0
        AND (   (@Staged = 0 AND @Live > 0)
             OR CAST(@Del AS DECIMAL(19,6)) > @MaxDeleteFraction * @Live))
        BEGIN
            ROLLBACK TRANSACTION;

            IF (NOT EXISTS (
                    SELECT 1
                        FROM arm.StageHold
                        WHERE LoadToken = @LoadToken
                ))
                BEGIN
                    INSERT INTO arm.StageHold (LoadToken, TableName, Scope, LiveRows, StagedRows, DeleteRows, MaxDeleteFraction)
                        VALUES (@LoadToken, N'arm.DemandForecast', @Scope, @Live, @Staged, @Del, @MaxDeleteFraction);
                END

            SET @Msg = CONCAT(N'arm.usp_Apply_DemandForecast: SHRINK GUARD (', @Scope, N'): S=', @Live, N' live, N=', @Staged,
                              N' staged, Del=', @Del, N' would be tombstoned (max ', @MaxDeleteFraction,
                              N' x S). Nothing changed; stage token ', @LoadToken, N' kept for diagnosis.');
            THROW 51603, @Msg, 1;
        END

    -- 3a. Tombstone -------------------------------------------------------------------------
    UPDATE t
        SET t.IsDeleted = 1,
            t.ModifiedAtUtc = @Now
        FROM arm.DemandForecast AS t
        WHERE t.ForecastDate = @ForecastDate
          AND t.IsDeleted = 0
          AND NOT EXISTS (
                SELECT 1
                    FROM arm.DemandForecast_Stage AS s
                    WHERE s.LoadToken = @LoadToken
                      AND s.ForecastDate = t.ForecastDate
                      AND s.FlowDate = t.FlowDate
                      AND s.ModelId = t.ModelId
              );

    SET @Tombstoned = @@ROWCOUNT;

    -- 3b. Update / revive -------------------------------------------------------------------
    UPDATE t
        SET t.LastModifiedAt = s.LastModifiedAt,
            t.DateFrequency = s.DateFrequency,
            t.DateFrequencyDesc = s.DateFrequencyDesc,
            t.ModelType = s.ModelType,
            t.ModelTypeId = s.ModelTypeId,
            t.MarketType = s.MarketType,
            t.MarketTypeId = s.MarketTypeId,
            t.FunctionType = s.FunctionType,
            t.FunctionTypeId = s.FunctionTypeId,
            t.PointOfView = s.PointOfView,
            t.Domain = s.Domain,
            t.DomainId = s.DomainId,
            t.Region = s.Region,
            t.RegionId = s.RegionId,
            t.Subregion = s.Subregion,
            t.SubregionId = s.SubregionId,
            t.Uom = s.Uom,
            t.Volume = s.Volume,
            t.IsDeleted = 0,
            t.ModifiedAtUtc = @Now
        FROM arm.DemandForecast AS t
            JOIN arm.DemandForecast_Stage AS s
                ON  s.ForecastDate = t.ForecastDate
                AND s.FlowDate = t.FlowDate
                AND s.ModelId = t.ModelId
        WHERE s.LoadToken = @LoadToken
          AND (   t.IsDeleted = 1
               OR EXISTS (
                    SELECT s.DateFrequency COLLATE Latin1_General_BIN2, s.DateFrequencyDesc COLLATE Latin1_General_BIN2,
                           s.ModelType COLLATE Latin1_General_BIN2, s.ModelTypeId,
                           s.MarketType COLLATE Latin1_General_BIN2, s.MarketTypeId,
                           s.FunctionType COLLATE Latin1_General_BIN2, s.FunctionTypeId,
                           s.PointOfView COLLATE Latin1_General_BIN2,
                           s.Domain COLLATE Latin1_General_BIN2, s.DomainId,
                           s.Region COLLATE Latin1_General_BIN2, s.RegionId,
                           s.Subregion COLLATE Latin1_General_BIN2, s.SubregionId,
                           s.Uom COLLATE Latin1_General_BIN2, s.Volume
                    EXCEPT
                    SELECT t.DateFrequency, t.DateFrequencyDesc,
                           t.ModelType, t.ModelTypeId,
                           t.MarketType, t.MarketTypeId,
                           t.FunctionType, t.FunctionTypeId,
                           t.PointOfView,
                           t.Domain, t.DomainId,
                           t.Region, t.RegionId,
                           t.Subregion, t.SubregionId,
                           t.Uom, t.Volume
                  ));

    SET @Updated = @@ROWCOUNT;

    -- 3c. Insert ------------------------------------------------------------------------------
    INSERT INTO arm.DemandForecast
    (
        ForecastDate, FlowDate, ModelId,
        LastModifiedAt, DateFrequency, DateFrequencyDesc, ModelType, ModelTypeId, MarketType, MarketTypeId,
        FunctionType, FunctionTypeId, PointOfView, Domain, DomainId, Region, RegionId, Subregion, SubregionId,
        Uom, Volume,
        IsDeleted, ModifiedAtUtc, CreatedAtUtc
    )
        SELECT s.ForecastDate, s.FlowDate, s.ModelId,
               s.LastModifiedAt, s.DateFrequency, s.DateFrequencyDesc, s.ModelType, s.ModelTypeId, s.MarketType, s.MarketTypeId,
               s.FunctionType, s.FunctionTypeId, s.PointOfView, s.Domain, s.DomainId, s.Region, s.RegionId, s.Subregion, s.SubregionId,
               s.Uom, s.Volume,
               0, @Now, @Now
            FROM arm.DemandForecast_Stage AS s
            WHERE s.LoadToken = @LoadToken
              AND NOT EXISTS (
                    SELECT 1
                        FROM arm.DemandForecast AS t
                        WHERE t.ForecastDate = s.ForecastDate
                          AND t.FlowDate = s.FlowDate
                          AND t.ModelId = s.ModelId
                  );

    SET @Inserted = @@ROWCOUNT;

    -- 4. Finish ------------------------------------------------------------------------------
    DELETE FROM arm.DemandForecast_Stage
        WHERE LoadToken = @LoadToken;

    COMMIT TRANSACTION;

    SELECT @Inserted AS Inserted, @Updated AS Updated, @Tombstoned AS Tombstoned;
END
GO

CREATE OR ALTER PROCEDURE arm.usp_Discard_DemandForecastStage
    @LoadToken UNIQUEIDENTIFIER
AS
BEGIN
    SET NOCOUNT ON;

    DECLARE @Discarded INT;

    DELETE FROM arm.DemandForecast_Stage
        WHERE LoadToken = @LoadToken;

    SET @Discarded = @@ROWCOUNT;

    SELECT @Discarded AS DiscardedRows;
END
GO

-- =====================================================================================
-- arm.usp_ReserveApiRequest - the request ledger (P3), as sql/GridStatusIO/005.
-- Atomically reserves ONE request for @BudgetDay if fewer than @DailyLimit have been made.
-- Called immediately before every HTTP send (every page, every retry), so the count is
-- exact across processes. @Granted = 0 means the hard daily cap is reached: stop the run.
-- A NULL @DailyLimit refuses (fails closed).
-- =====================================================================================
CREATE OR ALTER PROCEDURE arm.usp_ReserveApiRequest
    @BudgetDay  DATE,
    @DailyLimit INT,
    @Granted    BIT OUTPUT,
    @Used       INT OUTPUT
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    BEGIN TRANSACTION;

    -- UPDLOCK + HOLDLOCK: two concurrent callers cannot both insert the day's row, and the
    -- increment below cannot overshoot the limit.
    IF (NOT EXISTS (
            SELECT 1
                FROM arm.ApiRequestBudget WITH (UPDLOCK, HOLDLOCK)
                WHERE BudgetDay = @BudgetDay
        ))
        BEGIN
            INSERT INTO arm.ApiRequestBudget (BudgetDay)
                VALUES (@BudgetDay);
        END

    UPDATE arm.ApiRequestBudget
        SET Requests = Requests + 1,
            LastRequestAtUtc = SYSUTCDATETIME()
        WHERE BudgetDay = @BudgetDay
          AND Requests < @DailyLimit;

    SET @Granted = CASE WHEN @@ROWCOUNT = 1 THEN 1 ELSE 0 END;

    IF (@Granted = 0)
        BEGIN
            UPDATE arm.ApiRequestBudget
                SET Refused = Refused + 1
                WHERE BudgetDay = @BudgetDay;
        END

    SELECT @Used = Requests
        FROM arm.ApiRequestBudget
        WHERE BudgetDay = @BudgetDay;

    COMMIT TRANSACTION;
END
GO

-- =====================================================================================
-- arm.usp_ValidateLoad - bounded post-run checks (design §7.4). OBSERVATIONAL: it never
-- fails a run. Every check reads a bounded window (the Criterion rule: one unbounded check
-- times out and takes every other finding with it). The windows default from Central
-- "today"; the loader passes them from the work-unit provider's helper so both agree.
--   1. Forecast: after the deadline a vintage exists for today; today's (else the newest)
--      vintage is within +-5% of the previous one; no vintage missing in the last 30 days
--      (never before the first vintage arm holds).
--   2. Flows: every Daily FlowDate in [today-35, today-1] holds >= 90% of the median live
--      row count of its own trailing 28 days (days with rows only). Reads ~63 days.
--   3. Balances: 720 +- 5 live Daily rows per day in [today-399, today-1].
--   4. Stage: tokens older than StaleStageHours that were never applied or discarded, and
--      shrink-guard trips in that window.
-- Returns (Severity, Check, Detail). Give the caller a generous command timeout (300 s).
-- =====================================================================================
CREATE OR ALTER PROCEDURE arm.usp_ValidateLoad
    @Today                       DATE         = NULL,   -- Central date of the run start; NULL = now
    @ForecastDeadlineHourCentral INT          = 10,
    @ForecastDeadlinePassed      BIT          = NULL,   -- NULL = derived from the Central clock
    @ForecastLookbackDays        INT          = 30,
    @ForecastRowTolerance        DECIMAL(9,6) = 0.05,
    @FlowsCheckDays              INT          = 35,
    @FlowsBaselineDays           INT          = 28,
    @FlowsMinFraction            DECIMAL(9,6) = 0.90,
    @BalancesCheckDays           INT          = 399,
    @BalancesExpectedRows        INT          = 720,
    @BalancesTolerance           INT          = 5,
    @StaleStageHours             INT          = 24,
    @MaxExamples                 INT          = 10
AS
BEGIN
    SET NOCOUNT ON;

    DECLARE @NowCentral DATETIMEOFFSET(3) = SYSDATETIMEOFFSET() AT TIME ZONE 'Central Standard Time';

    IF (@Today IS NULL)
        BEGIN
            SET @Today = CAST(@NowCentral AS DATE);
        END

    IF (@ForecastDeadlineHourCentral IS NULL OR @ForecastDeadlineHourCentral NOT BETWEEN 0 AND 23)
        BEGIN
            SET @ForecastDeadlineHourCentral = 10;
        END

    IF (@ForecastDeadlinePassed IS NULL)
        BEGIN
            SET @ForecastDeadlinePassed = CASE
                                              WHEN @Today < CAST(@NowCentral AS DATE) THEN 1
                                              WHEN DATEPART(HOUR, @NowCentral) >= @ForecastDeadlineHourCentral THEN 1
                                              ELSE 0
                                          END;
        END

    IF (@ForecastLookbackDays IS NULL OR @ForecastLookbackDays NOT BETWEEN 1 AND 365)
        BEGIN
            SET @ForecastLookbackDays = 30;
        END

    IF (@FlowsCheckDays IS NULL OR @FlowsCheckDays NOT BETWEEN 1 AND 400)
        BEGIN
            SET @FlowsCheckDays = 35;
        END

    IF (@FlowsBaselineDays IS NULL OR @FlowsBaselineDays NOT BETWEEN 1 AND 400)
        BEGIN
            SET @FlowsBaselineDays = 28;
        END

    IF (@BalancesCheckDays IS NULL OR @BalancesCheckDays NOT BETWEEN 1 AND 999)
        BEGIN
            SET @BalancesCheckDays = 399;
        END

    IF (@StaleStageHours IS NULL OR @StaleStageHours < 1)
        BEGIN
            SET @StaleStageHours = 24;
        END

    IF (@MaxExamples IS NULL OR @MaxExamples < 1)
        BEGIN
            SET @MaxExamples = 10;
        END

    SET @ForecastRowTolerance = ISNULL(@ForecastRowTolerance, 0.05);
    SET @FlowsMinFraction = ISNULL(@FlowsMinFraction, 0.90);
    SET @BalancesExpectedRows = ISNULL(@BalancesExpectedRows, 720);
    SET @BalancesTolerance = ISNULL(@BalancesTolerance, 5);

    DECLARE @Findings TABLE
    (
        Severity VARCHAR(10)   NOT NULL,
        Check_   VARCHAR(60)   NOT NULL,
        Detail   NVARCHAR(400) NOT NULL
    );

    DECLARE @Tally TABLE (n INT NOT NULL PRIMARY KEY);

    INSERT INTO @Tally (n)
        SELECT a.n + 10 * b.n + 100 * c.n
            FROM (VALUES (0), (1), (2), (3), (4), (5), (6), (7), (8), (9)) AS a (n)
                CROSS JOIN (VALUES (0), (1), (2), (3), (4), (5), (6), (7), (8), (9)) AS b (n)
                CROSS JOIN (VALUES (0), (1), (2), (3), (4), (5), (6), (7), (8), (9)) AS c (n);

    DECLARE @Bad TABLE (D DATE NOT NULL PRIMARY KEY, N INT NOT NULL);

    DECLARE @Count        INT,
            @Examples     NVARCHAR(400),
            @FirstVintage DATE,
            @CurDate      DATE,
            @CurRows      INT,
            @PrevDate     DATE,
            @PrevRows     INT,
            @StaleBefore  DATETIME2(3) = DATEADD(HOUR, -@StaleStageHours, SYSUTCDATETIME());

    -- ---- 1. Forecast ----------------------------------------------------------------------
    DECLARE @Vintages TABLE (ForecastDate DATE NOT NULL PRIMARY KEY, LiveRows INT NOT NULL);

    INSERT INTO @Vintages (ForecastDate, LiveRows)
        SELECT f.ForecastDate, COUNT(*)
            FROM arm.DemandForecast AS f
            WHERE f.ForecastDate BETWEEN DATEADD(DAY, -@ForecastLookbackDays, @Today) AND @Today
              AND f.IsDeleted = 0
            GROUP BY f.ForecastDate;

    SELECT @FirstVintage = MIN(f.ForecastDate)
        FROM arm.DemandForecast AS f;

    IF (@ForecastDeadlinePassed = 1
        AND NOT EXISTS (
                SELECT 1
                    FROM @Vintages
                    WHERE ForecastDate = @Today
            ))
        BEGIN
            INSERT INTO @Findings (Severity, Check_, Detail)
                VALUES ('WARN', 'ForecastMissingToday',
                        CONCAT(N'No live arm.DemandForecast vintage for ', CONVERT(CHAR(10), @Today, 23),
                               N' after the ', @ForecastDeadlineHourCentral, N':00 CT deadline. A vintage not captured on its day is lost.'));
        END

    SELECT TOP (1) @CurDate = v.ForecastDate, @CurRows = v.LiveRows
        FROM @Vintages AS v
        ORDER BY v.ForecastDate DESC;

    SELECT TOP (1) @PrevDate = v.ForecastDate, @PrevRows = v.LiveRows
        FROM @Vintages AS v
        WHERE v.ForecastDate < @CurDate
        ORDER BY v.ForecastDate DESC;

    IF (@CurRows IS NOT NULL
        AND @PrevRows > 0
        AND ABS(@CurRows - @PrevRows) > @ForecastRowTolerance * @PrevRows)
        BEGIN
            INSERT INTO @Findings (Severity, Check_, Detail)
                VALUES ('WARN', 'ForecastRowCount',
                        CONCAT(N'Vintage ', CONVERT(CHAR(10), @CurDate, 23), N' has ', @CurRows, N' live rows; vintage ',
                               CONVERT(CHAR(10), @PrevDate, 23), N' had ', @PrevRows, N' (tolerance +-', @ForecastRowTolerance * 100, N'%).'));
        END

    INSERT INTO @Bad (D, N)
        SELECT DATEADD(DAY, -1 - t.n, @Today), 0
            FROM @Tally AS t
            WHERE t.n < @ForecastLookbackDays
              AND DATEADD(DAY, -1 - t.n, @Today) >= @FirstVintage
              AND NOT EXISTS (
                    SELECT 1
                        FROM @Vintages AS v
                        WHERE v.ForecastDate = DATEADD(DAY, -1 - t.n, @Today)
                  );

    SELECT @Count = COUNT(*)
        FROM @Bad;

    IF (@Count > 0)
        BEGIN
            SELECT @Examples = STRING_AGG(CONVERT(NVARCHAR(10), x.D, 23), N', ') WITHIN GROUP (ORDER BY x.D)
                FROM (
                    SELECT TOP (@MaxExamples) b.D
                        FROM @Bad AS b
                        ORDER BY b.D DESC
                ) AS x;

            INSERT INTO @Findings (Severity, Check_, Detail)
                VALUES ('WARN', 'ForecastVintageMissing',
                        LEFT(CONCAT(@Count, N' vintage(s) missing in the last ', @ForecastLookbackDays, N' days: ', @Examples), 400));
        END

    DELETE FROM @Bad;

    -- ---- 2. Pipeline flows, Daily ---------------------------------------------------------
    DECLARE @FlowsTo           DATE = DATEADD(DAY, -1, @Today),
            @FlowsFrom         DATE = DATEADD(DAY, -@FlowsCheckDays, @Today),
            @FlowsBaselineFrom DATE = DATEADD(DAY, -(@FlowsCheckDays + @FlowsBaselineDays), @Today);

    DECLARE @FlowCounts TABLE (FlowDate DATE NOT NULL PRIMARY KEY, LiveRows INT NOT NULL);

    INSERT INTO @FlowCounts (FlowDate, LiveRows)
        SELECT p.FlowDate, COUNT(*)
            FROM arm.PipelineFlows AS p
            WHERE p.FlowDate BETWEEN @FlowsBaselineFrom AND @FlowsTo
              AND p.DateFrequency = N'Daily'
              AND p.IsDeleted = 0
            GROUP BY p.FlowDate;

    INSERT INTO @FlowCounts (FlowDate, LiveRows)
        SELECT DATEADD(DAY, t.n, @FlowsBaselineFrom), 0
            FROM @Tally AS t
            WHERE DATEADD(DAY, t.n, @FlowsBaselineFrom) <= @FlowsTo
              AND NOT EXISTS (
                    SELECT 1
                        FROM @FlowCounts AS c
                        WHERE c.FlowDate = DATEADD(DAY, t.n, @FlowsBaselineFrom)
                  );

    INSERT INTO @Bad (D, N)
        SELECT c.FlowDate, c.LiveRows
            FROM @FlowCounts AS c
                CROSS APPLY (
                    SELECT TOP (1) PERCENTILE_CONT(0.5) WITHIN GROUP (ORDER BY b.LiveRows) OVER () AS Median
                        FROM @FlowCounts AS b
                        WHERE b.FlowDate >= DATEADD(DAY, -@FlowsBaselineDays, c.FlowDate)
                          AND b.FlowDate < c.FlowDate
                          AND b.LiveRows > 0
                ) AS m
            WHERE c.FlowDate BETWEEN @FlowsFrom AND @FlowsTo
              AND c.LiveRows < @FlowsMinFraction * m.Median;

    SELECT @Count = COUNT(*)
        FROM @Bad;

    IF (@Count > 0)
        BEGIN
            SELECT @Examples = STRING_AGG(CONCAT(CONVERT(NVARCHAR(10), x.D, 23), N'=', x.N), N', ') WITHIN GROUP (ORDER BY x.D)
                FROM (
                    SELECT TOP (@MaxExamples) b.D, b.N
                        FROM @Bad AS b
                        ORDER BY b.D DESC
                ) AS x;

            INSERT INTO @Findings (Severity, Check_, Detail)
                VALUES ('WARN', 'FlowsDailyLow',
                        LEFT(CONCAT(@Count, N' Daily flow day(s) in ', CONVERT(CHAR(10), @FlowsFrom, 23), N'..', CONVERT(CHAR(10), @FlowsTo, 23),
                                    N' hold < ', @FlowsMinFraction * 100, N'% of their trailing-', @FlowsBaselineDays,
                                    N'-day median of live rows (day=rows): ', @Examples), 400));
        END

    DELETE FROM @Bad;

    -- ---- 3. Market balances, Daily --------------------------------------------------------
    DECLARE @BalTo   DATE = DATEADD(DAY, -1, @Today),
            @BalFrom DATE = DATEADD(DAY, -@BalancesCheckDays, @Today);

    INSERT INTO @Bad (D, N)
        SELECT DATEADD(DAY, t.n, @BalFrom), ISNULL(c.LiveRows, 0)
            FROM @Tally AS t
                LEFT JOIN (
                    SELECT b.FlowDate, COUNT(*) AS LiveRows
                        FROM arm.MarketBalances AS b
                        WHERE b.FlowDate BETWEEN @BalFrom AND @BalTo
                          AND b.DateFrequency = N'Daily'
                          AND b.IsDeleted = 0
                        GROUP BY b.FlowDate
                ) AS c
                    ON c.FlowDate = DATEADD(DAY, t.n, @BalFrom)
            WHERE DATEADD(DAY, t.n, @BalFrom) <= @BalTo
              AND ABS(ISNULL(c.LiveRows, 0) - @BalancesExpectedRows) > @BalancesTolerance;

    SELECT @Count = COUNT(*)
        FROM @Bad;

    IF (@Count > 0)
        BEGIN
            SELECT @Examples = STRING_AGG(CONCAT(CONVERT(NVARCHAR(10), x.D, 23), N'=', x.N), N', ') WITHIN GROUP (ORDER BY x.D)
                FROM (
                    SELECT TOP (@MaxExamples) b.D, b.N
                        FROM @Bad AS b
                        ORDER BY b.D DESC
                ) AS x;

            INSERT INTO @Findings (Severity, Check_, Detail)
                VALUES ('WARN', 'BalancesDailyCount',
                        LEFT(CONCAT(@Count, N' Daily balance day(s) in ', CONVERT(CHAR(10), @BalFrom, 23), N'..', CONVERT(CHAR(10), @BalTo, 23),
                                    N' are outside ', @BalancesExpectedRows, N' +- ', @BalancesTolerance, N' live rows (day=rows): ', @Examples), 400));
        END

    DELETE FROM @Bad;

    -- ---- 4. Stage tokens and shrink-guard trips -------------------------------------------
    INSERT INTO @Findings (Severity, Check_, Detail)
        SELECT 'WARN', 'StaleStageToken',
               CONCAT(COUNT(DISTINCT s.LoadToken), N' token(s) in arm.PipelineFlows_Stage staged before ',
                      CONVERT(CHAR(19), @StaleBefore, 120), N' UTC were never applied or discarded')
            FROM arm.PipelineFlows_Stage AS s
            WHERE s.StagedAt < @StaleBefore
              AND NOT EXISTS (
                    SELECT 1
                        FROM arm.StageHold AS h
                        WHERE h.LoadToken = s.LoadToken
                          AND h.HeldAtUtc >= @StaleBefore
                  )
            HAVING COUNT(*) > 0;

    INSERT INTO @Findings (Severity, Check_, Detail)
        SELECT 'WARN', 'StaleStageToken',
               CONCAT(COUNT(DISTINCT s.LoadToken), N' token(s) in arm.MarketBalances_Stage staged before ',
                      CONVERT(CHAR(19), @StaleBefore, 120), N' UTC were never applied or discarded')
            FROM arm.MarketBalances_Stage AS s
            WHERE s.StagedAt < @StaleBefore
              AND NOT EXISTS (
                    SELECT 1
                        FROM arm.StageHold AS h
                        WHERE h.LoadToken = s.LoadToken
                          AND h.HeldAtUtc >= @StaleBefore
                  )
            HAVING COUNT(*) > 0;

    INSERT INTO @Findings (Severity, Check_, Detail)
        SELECT 'WARN', 'StaleStageToken',
               CONCAT(COUNT(DISTINCT s.LoadToken), N' token(s) in arm.DemandForecast_Stage staged before ',
                      CONVERT(CHAR(19), @StaleBefore, 120), N' UTC were never applied or discarded')
            FROM arm.DemandForecast_Stage AS s
            WHERE s.StagedAt < @StaleBefore
              AND NOT EXISTS (
                    SELECT 1
                        FROM arm.StageHold AS h
                        WHERE h.LoadToken = s.LoadToken
                          AND h.HeldAtUtc >= @StaleBefore
                  )
            HAVING COUNT(*) > 0;

    INSERT INTO @Findings (Severity, Check_, Detail)
        SELECT 'WARN', 'ShrinkGuardTrip',
               LEFT(CONCAT(h.TableName, N' ', h.Scope, N': S=', h.LiveRows, N' N=', h.StagedRows, N' Del=', h.DeleteRows,
                           N' (max ', h.MaxDeleteFraction, N' x S); token ', CONVERT(NVARCHAR(36), h.LoadToken),
                           N' held ', CONVERT(CHAR(19), h.HeldAtUtc, 120), N' UTC'), 400)
            FROM arm.StageHold AS h
            WHERE h.HeldAtUtc >= @StaleBefore;

    SELECT f.Severity, f.Check_ AS [Check], f.Detail
        FROM @Findings AS f
        ORDER BY f.Severity, f.Check_;
END
GO

-- =====================================================================================
-- arm.usp_ValidateIntegrity - FULL-HISTORY checks. Nothing calls it per run: it scans
-- arm.PipelineFlows end to end (~200M rows), so run it off-peak, on demand, with a generous
-- timeout. Same (Severity, Check, Detail) shape as arm.usp_ValidateLoad. Counts are exact;
-- @MaxExamples caps only the listed examples.
-- =====================================================================================
CREATE OR ALTER PROCEDURE arm.usp_ValidateIntegrity
    @Today                DATE         = NULL,   -- NULL = Central today
    @FlowsBaselineDays    INT          = 28,
    @FlowsMinFraction     DECIMAL(9,6) = 0.90,
    @BalancesExpectedRows INT          = 720,
    @BalancesTolerance    INT          = 5,
    @ForecastRowTolerance DECIMAL(9,6) = 0.05,
    @MaxExamples          INT          = 20
AS
BEGIN
    SET NOCOUNT ON;

    IF (@Today IS NULL)
        BEGIN
            SET @Today = CAST(SYSDATETIMEOFFSET() AT TIME ZONE 'Central Standard Time' AS DATE);
        END

    IF (@MaxExamples IS NULL OR @MaxExamples < 1)
        BEGIN
            SET @MaxExamples = 20;
        END

    SET @FlowsBaselineDays = ISNULL(@FlowsBaselineDays, 28);
    SET @FlowsMinFraction = ISNULL(@FlowsMinFraction, 0.90);
    SET @BalancesExpectedRows = ISNULL(@BalancesExpectedRows, 720);
    SET @BalancesTolerance = ISNULL(@BalancesTolerance, 5);
    SET @ForecastRowTolerance = ISNULL(@ForecastRowTolerance, 0.05);

    DECLARE @Findings TABLE
    (
        Severity VARCHAR(10)   NOT NULL,
        Check_   VARCHAR(60)   NOT NULL,
        Detail   NVARCHAR(400) NOT NULL
    );

    -- 0..9999 days: enough for balances from 2005.
    DECLARE @Tally TABLE (n INT NOT NULL PRIMARY KEY);

    INSERT INTO @Tally (n)
        SELECT a.n + 10 * b.n + 100 * c.n + 1000 * d.n
            FROM (VALUES (0), (1), (2), (3), (4), (5), (6), (7), (8), (9)) AS a (n)
                CROSS JOIN (VALUES (0), (1), (2), (3), (4), (5), (6), (7), (8), (9)) AS b (n)
                CROSS JOIN (VALUES (0), (1), (2), (3), (4), (5), (6), (7), (8), (9)) AS c (n)
                CROSS JOIN (VALUES (0), (1), (2), (3), (4), (5), (6), (7), (8), (9)) AS d (n);

    DECLARE @Counts TABLE (D DATE NOT NULL PRIMARY KEY, N INT NOT NULL);
    DECLARE @Bad TABLE (D DATE NOT NULL PRIMARY KEY, N INT NOT NULL);

    DECLARE @From     DATE,
            @To       DATE = DATEADD(DAY, -1, @Today),
            @Count    INT,
            @Examples NVARCHAR(400),
            @Median   FLOAT;

    -- ---- Pipeline flows, Daily: gaps and low days over all history -------------------------
    INSERT INTO @Counts (D, N)
        SELECT p.FlowDate, COUNT(*)
            FROM arm.PipelineFlows AS p
            WHERE p.DateFrequency = N'Daily'
              AND p.IsDeleted = 0
              AND p.FlowDate <= @To
            GROUP BY p.FlowDate;

    SELECT @From = MIN(D)
        FROM @Counts;

    IF (@From IS NOT NULL)
        BEGIN
            INSERT INTO @Counts (D, N)
                SELECT DATEADD(DAY, t.n, @From), 0
                    FROM @Tally AS t
                    WHERE DATEADD(DAY, t.n, @From) <= @To
                      AND NOT EXISTS (
                            SELECT 1
                                FROM @Counts AS c
                                WHERE c.D = DATEADD(DAY, t.n, @From)
                          );

            INSERT INTO @Bad (D, N)
                SELECT c.D, c.N
                    FROM @Counts AS c
                    WHERE c.N = 0;

            SELECT @Count = COUNT(*)
                FROM @Bad;

            IF (@Count > 0)
                BEGIN
                    SELECT @Examples = STRING_AGG(CONVERT(NVARCHAR(10), x.D, 23), N', ') WITHIN GROUP (ORDER BY x.D)
                        FROM (
                            SELECT TOP (@MaxExamples) b.D
                                FROM @Bad AS b
                                ORDER BY b.D
                        ) AS x;

                    INSERT INTO @Findings (Severity, Check_, Detail)
                        VALUES ('WARN', 'FlowsDailyGap',
                                LEFT(CONCAT(@Count, N' Daily flow day(s) between ', CONVERT(CHAR(10), @From, 23), N' and ',
                                            CONVERT(CHAR(10), @To, 23), N' have no live rows: ', @Examples), 400));
                END

            DELETE FROM @Bad;

            INSERT INTO @Bad (D, N)
                SELECT c.D, c.N
                    FROM @Counts AS c
                        CROSS APPLY (
                            SELECT TOP (1) PERCENTILE_CONT(0.5) WITHIN GROUP (ORDER BY b.N) OVER () AS Median
                                FROM @Counts AS b
                                WHERE b.D >= DATEADD(DAY, -@FlowsBaselineDays, c.D)
                                  AND b.D < c.D
                                  AND b.N > 0
                        ) AS m
                    WHERE c.N > 0
                      AND c.N < @FlowsMinFraction * m.Median;

            SELECT @Count = COUNT(*)
                FROM @Bad;

            IF (@Count > 0)
                BEGIN
                    SELECT @Examples = STRING_AGG(CONCAT(CONVERT(NVARCHAR(10), x.D, 23), N'=', x.N), N', ') WITHIN GROUP (ORDER BY x.D)
                        FROM (
                            SELECT TOP (@MaxExamples) b.D, b.N
                                FROM @Bad AS b
                                ORDER BY b.D
                        ) AS x;

                    INSERT INTO @Findings (Severity, Check_, Detail)
                        VALUES ('WARN', 'FlowsDailyLow',
                                LEFT(CONCAT(@Count, N' Daily flow day(s) hold < ', @FlowsMinFraction * 100, N'% of their trailing-',
                                            @FlowsBaselineDays, N'-day median (day=rows): ', @Examples), 400));
                END

            DELETE FROM @Bad;
        END

    DELETE FROM @Counts;

    -- ---- Pipeline flows, aggregates: summary per frequency ----------------------------------
    INSERT INTO @Findings (Severity, Check_, Detail)
        SELECT 'INFO', 'FlowsAggregateSummary',
               CONCAT(p.DateFrequency, N': ', COUNT(DISTINCT p.FlowDate), N' period date(s) ',
                      CONVERT(CHAR(10), MIN(p.FlowDate), 23), N'..', CONVERT(CHAR(10), MAX(p.FlowDate), 23),
                      N', ', COUNT(*), N' live row(s)')
            FROM arm.PipelineFlows AS p
            WHERE p.DateFrequency <> N'Daily'
              AND p.IsDeleted = 0
            GROUP BY p.DateFrequency;

    -- ---- Market balances, Daily: every day from the first to yesterday -----------------------
    INSERT INTO @Counts (D, N)
        SELECT b.FlowDate, COUNT(*)
            FROM arm.MarketBalances AS b
            WHERE b.DateFrequency = N'Daily'
              AND b.IsDeleted = 0
              AND b.FlowDate <= @To
            GROUP BY b.FlowDate;

    SET @From = NULL;

    SELECT @From = MIN(D)
        FROM @Counts;

    IF (@From IS NOT NULL)
        BEGIN
            INSERT INTO @Bad (D, N)
                SELECT DATEADD(DAY, t.n, @From), ISNULL(c.N, 0)
                    FROM @Tally AS t
                        LEFT JOIN @Counts AS c
                            ON c.D = DATEADD(DAY, t.n, @From)
                    WHERE DATEADD(DAY, t.n, @From) <= @To
                      AND ABS(ISNULL(c.N, 0) - @BalancesExpectedRows) > @BalancesTolerance;

            SELECT @Count = COUNT(*)
                FROM @Bad;

            IF (@Count > 0)
                BEGIN
                    SELECT @Examples = STRING_AGG(CONCAT(CONVERT(NVARCHAR(10), x.D, 23), N'=', x.N), N', ') WITHIN GROUP (ORDER BY x.D)
                        FROM (
                            SELECT TOP (@MaxExamples) b.D, b.N
                                FROM @Bad AS b
                                ORDER BY b.D
                        ) AS x;

                    INSERT INTO @Findings (Severity, Check_, Detail)
                        VALUES ('WARN', 'BalancesDailyCount',
                                LEFT(CONCAT(@Count, N' Daily balance day(s) between ', CONVERT(CHAR(10), @From, 23), N' and ',
                                            CONVERT(CHAR(10), @To, 23), N' are outside ', @BalancesExpectedRows, N' +- ',
                                            @BalancesTolerance, N' live rows (day=rows): ', @Examples), 400));
                END

            DELETE FROM @Bad;
        END

    DELETE FROM @Counts;

    INSERT INTO @Findings (Severity, Check_, Detail)
        SELECT 'INFO', 'BalancesAggregateSummary',
               CONCAT(b.DateFrequency, N': ', COUNT(DISTINCT b.FlowDate), N' period date(s) ',
                      CONVERT(CHAR(10), MIN(b.FlowDate), 23), N'..', CONVERT(CHAR(10), MAX(b.FlowDate), 23),
                      N', ', COUNT(*), N' live row(s)')
            FROM arm.MarketBalances AS b
            WHERE b.DateFrequency <> N'Daily'
              AND b.IsDeleted = 0
            GROUP BY b.DateFrequency;

    -- ---- Forecast: missing vintages, and vintages off the median size -------------------------
    INSERT INTO @Counts (D, N)
        SELECT f.ForecastDate, COUNT(*)
            FROM arm.DemandForecast AS f
            WHERE f.IsDeleted = 0
            GROUP BY f.ForecastDate;

    SET @From = NULL;

    SELECT @From = MIN(D)
        FROM @Counts;

    IF (@From IS NOT NULL)
        BEGIN
            INSERT INTO @Bad (D, N)
                SELECT DATEADD(DAY, t.n, @From), 0
                    FROM @Tally AS t
                    WHERE DATEADD(DAY, t.n, @From) <= @To
                      AND NOT EXISTS (
                            SELECT 1
                                FROM @Counts AS c
                                WHERE c.D = DATEADD(DAY, t.n, @From)
                          );

            SELECT @Count = COUNT(*)
                FROM @Bad;

            IF (@Count > 0)
                BEGIN
                    SELECT @Examples = STRING_AGG(CONVERT(NVARCHAR(10), x.D, 23), N', ') WITHIN GROUP (ORDER BY x.D)
                        FROM (
                            SELECT TOP (@MaxExamples) b.D
                                FROM @Bad AS b
                                ORDER BY b.D
                        ) AS x;

                    INSERT INTO @Findings (Severity, Check_, Detail)
                        VALUES ('WARN', 'ForecastVintageMissing',
                                LEFT(CONCAT(@Count, N' vintage(s) missing between ', CONVERT(CHAR(10), @From, 23), N' and ',
                                            CONVERT(CHAR(10), @To, 23), N' (lost for good; the vendor serves only the current one): ',
                                            @Examples), 400));
                END

            DELETE FROM @Bad;

            SELECT TOP (1) @Median = PERCENTILE_CONT(0.5) WITHIN GROUP (ORDER BY c.N) OVER ()
                FROM @Counts AS c;

            INSERT INTO @Bad (D, N)
                SELECT c.D, c.N
                    FROM @Counts AS c
                    WHERE ABS(c.N - @Median) > @ForecastRowTolerance * @Median;

            SELECT @Count = COUNT(*)
                FROM @Bad;

            IF (@Count > 0)
                BEGIN
                    SELECT @Examples = STRING_AGG(CONCAT(CONVERT(NVARCHAR(10), x.D, 23), N'=', x.N), N', ') WITHIN GROUP (ORDER BY x.D)
                        FROM (
                            SELECT TOP (@MaxExamples) b.D, b.N
                                FROM @Bad AS b
                                ORDER BY b.D
                        ) AS x;

                    INSERT INTO @Findings (Severity, Check_, Detail)
                        VALUES ('WARN', 'ForecastRowCount',
                                LEFT(CONCAT(@Count, N' vintage(s) differ from the median of ', @Median, N' live rows by more than ',
                                            @ForecastRowTolerance * 100, N'% (vintage=rows): ', @Examples), 400));
                END

            DELETE FROM @Bad;
        END

    -- ---- Tombstones and stage ------------------------------------------------------------------
    INSERT INTO @Findings (Severity, Check_, Detail)
        SELECT 'INFO', 'Tombstones',
               CONCAT(N'arm.PipelineFlows: ', COUNT(*), N' tombstoned row(s)')
            FROM arm.PipelineFlows AS p
            WHERE p.IsDeleted = 1;

    INSERT INTO @Findings (Severity, Check_, Detail)
        SELECT 'INFO', 'Tombstones',
               CONCAT(N'arm.MarketBalances: ', COUNT(*), N' tombstoned row(s)')
            FROM arm.MarketBalances AS b
            WHERE b.IsDeleted = 1;

    INSERT INTO @Findings (Severity, Check_, Detail)
        SELECT 'INFO', 'Tombstones',
               CONCAT(N'arm.DemandForecast: ', COUNT(*), N' tombstoned row(s)')
            FROM arm.DemandForecast AS f
            WHERE f.IsDeleted = 1;

    DECLARE @FlowsTokens    INT,
            @BalancesTokens INT,
            @ForecastTokens INT;

    SELECT @FlowsTokens = COUNT(DISTINCT s.LoadToken)
        FROM arm.PipelineFlows_Stage AS s;

    SELECT @BalancesTokens = COUNT(DISTINCT s.LoadToken)
        FROM arm.MarketBalances_Stage AS s;

    SELECT @ForecastTokens = COUNT(DISTINCT s.LoadToken)
        FROM arm.DemandForecast_Stage AS s;

    INSERT INTO @Findings (Severity, Check_, Detail)
        VALUES ('INFO', 'StageTokens',
                CONCAT(N'Stage tokens present: PipelineFlows ', @FlowsTokens, N', MarketBalances ', @BalancesTokens,
                       N', DemandForecast ', @ForecastTokens));

    SELECT f.Severity, f.Check_ AS [Check], f.Detail
        FROM @Findings AS f
        ORDER BY f.Severity, f.Check_;
END
GO
