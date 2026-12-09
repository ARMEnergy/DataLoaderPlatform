-- =============================================================================
-- 2026-12-09_MakoSyncIceGasForwardsV3.sql
-- Target: ARMH-OPSDB01 / Mako.  Creates CDW.USP_SYNC_ICE_Gas_Forwards_V3, an
-- incremental replacement for CDW.USP_SYNC_ICE_Gas_Forwards_V2. It writes the
-- SAME table, CDW.ICE_Gas_Forwards_V2, with the same rows V2 would produce.
--
-- WHY. V2 truncates CDW.ICE_Gas_Forwards_V2 (31.9M rows, 1,704 trade dates) and
-- rebuilds all of it every night from vendor.ice_raw_settles (233.7M rows).
-- But only 1-4 trade dates actually change per day: measured 2026-12-01..08
-- on ice_raw_settles.conduit_last_update. Together with V1, that rebuild
-- (CDW.USP_SYNC_ICE_Gas_Forwards_All, "Sync CDW" in vendor.ICE_Loader_Log)
-- takes 11-14 minutes. It runs last in ICE's 21:30 post-run chain and has been
-- cut off by the chain's 1800 s timeout on 6 of 8 nights since 2026-11-27.
--
-- WHAT "UPDATED" MEANS HERE. vendor.ice_raw_settles has no ModifiedAtUtc
-- column. Its conduit_last_update IS ICE.arm.Futures.ModifiedAtUtc /
-- ICE.arm.ICEClearedPowerFutures.ModifiedAtUtc, copied by DLP.merge_ice_raw_settles
-- (step 28), and it is indexed (idx_ice_raw_settles_conduit_last_update).
-- Platts uses the same convention: vendor.platts_natural_gas.conduit_last_update
-- is Platts' ModifiedAtUtc, copied by DLP.merge_platts.
--
-- HOW. Each output row depends on whole trade dates, not on single source rows.
-- CAL, Quarter and Season average every strip of a trade date, and -FP rows
-- add that date's Henry Hub price. So the unit of refresh is a TRADE DATE:
--   1. Find the source rows changed since the watermark, minus @LookbackHours.
--   2. Their trade dates are "affected". A changed Henry Hub (contract 'H') row
--      also affects later trade dates whose -FP rows carry that H price forward,
--      up to the next H settlement for that strip or the end of the strip month.
--   3. Rebuild Tenor/CAL/Quarter/Season (and -FP) for the affected trade dates
--      only, using V2's logic unchanged.
--   4. Rebuild 'Gas Daily' (Platts) for Platts dates that changed.
--   5. Rebuild 'Power Daily' (WZA/WZC, TradeDate NULL) only if a WZA/WZC row
--      changed. It is about 4,400 rows and has no trade date to scope by.
--   6. In ONE transaction: delete those slices, insert the new ones, move the
--      watermarks. Readers never see a half-refreshed trade date.
--
-- WATERMARKS live in CDW.SyncWatermark, created below if missing: one row per
-- source, holding the highest conduit_last_update already synced. If a
-- watermark row is missing, the proc does a FULL refresh, equivalent to V2.
--
-- PARAMETERS
--   @FullRefresh   1 = truncate and rebuild everything, as V2 does. Use it after
--                  editing CDW.ICE_Contracts, which this proc cannot detect.
--   @LookbackHours How far behind the watermark to re-read, default 24. This is
--                  the same 1-day overlap DLP.merge_ice_raw_settles uses.
--                  It covers rows copied into Mako after rows with a later
--                  ModifiedAtUtc.
--
-- NOT DETECTED, deliberately the same as the merges that feed it:
--   * rows DELETED from vendor.ice_raw_settles or Platts (neither merge deletes);
--   * edits to CDW.ICE_Contracts (run with @FullRefresh = 1);
--   * source rows that reach Mako more than @LookbackHours after their
--     ModifiedAtUtc, for example after step 28 has failed for days. Run with
--     @FullRefresh = 1 after such an outage.
--
-- DEPLOY: running this script creates objects in Mako, so it is a
-- PRODUCTION WRITE. The owner runs it. To switch over, change
-- CDW.USP_SYNC_ICE_Gas_Forwards_All to call _V3 instead of _V2. The first V3
-- run finds no watermark and does a full refresh (about as long as V2 today);
-- every run after that is incremental.
-- =============================================================================
USE Mako;
GO

IF (OBJECT_ID(N'CDW.SyncWatermark', N'U') IS NULL)
    BEGIN
        CREATE TABLE CDW.SyncWatermark
        (
            SyncName          VARCHAR(128) NOT NULL,
            LastModifiedAtUtc DATETIME2(7) NOT NULL,   -- highest source conduit_last_update synced
            UpdatedAt         DATETIME     NOT NULL CONSTRAINT DF_CDW_SyncWatermark_UpdatedAt DEFAULT (GETDATE()),
            CONSTRAINT PK_CDW_SyncWatermark PRIMARY KEY CLUSTERED (SyncName)
        );
    END
GO

CREATE OR ALTER PROC CDW.USP_SYNC_ICE_Gas_Forwards_V3
    @FullRefresh   BIT = 0,
    @LookbackHours INT = 24
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @LastUpdated   DATETIME = GETDATE(),
            @IceWmName     VARCHAR(128) = 'ICE_Gas_Forwards_V2:vendor.ice_raw_settles',
            @PlattsWmName  VARCHAR(128) = 'ICE_Gas_Forwards_V2:vendor.platts_natural_gas',
            @IceWm         DATETIME2(7),
            @PlattsWm      DATETIME2(7),
            @IceNewWm      DATETIME2(7),
            @PlattsNewWm   DATETIME2(7),
            @PowerChanged  BIT = 0,
            @MaxTradeDate  DATE,
            @MinHenryDate  DATE,
            @Deleted       INT = 0,
            @Inserted      INT = 0,
            @TradeDates    INT,
            @PlattsDates   INT;

    IF (@LookbackHours IS NULL OR @LookbackHours < 0)
        BEGIN
            SET @LookbackHours = 24;
        END

    SELECT @IceWm = LastModifiedAtUtc
        FROM CDW.SyncWatermark
        WHERE SyncName = @IceWmName;

    SELECT @PlattsWm = LastModifiedAtUtc
        FROM CDW.SyncWatermark
        WHERE SyncName = @PlattsWmName;

    -- No watermark yet (first run) = full refresh, so the table is guaranteed
    -- complete before the incremental runs start.
    IF (@IceWm IS NULL OR @PlattsWm IS NULL)
        BEGIN
            SET @FullRefresh = 1;
        END

    DROP TABLE IF EXISTS #changed;
    DROP TABLE IF EXISTS #dates;
    DROP TABLE IF EXISTS #pdates;
    DROP TABLE IF EXISTS #base;
    DROP TABLE IF EXISTS #henry;
    DROP TABLE IF EXISTS #Final;

    CREATE TABLE #changed
    (
        trade_date          DATE         NOT NULL,
        strip               DATE         NOT NULL,
        contract            VARCHAR(8)   NOT NULL,
        conduit_last_update DATETIME2(7) NULL
    );

    -- IGNORE_DUP_KEY: steps 2a and 2b may both add the same date.
    CREATE TABLE #dates  (trade_date DATE NOT NULL PRIMARY KEY WITH (IGNORE_DUP_KEY = ON));
    CREATE TABLE #pdates ([date]     DATE NOT NULL PRIMARY KEY WITH (IGNORE_DUP_KEY = ON));

    SELECT @MinHenryDate = MIN(trade_date)
        FROM vendor.ice_raw_settles
        WHERE contract = 'H';

    -- -------------------------------------------------------------------------
    -- 1 + 2. Affected ICE trade dates, Platts dates, and the Power Daily flag
    -- -------------------------------------------------------------------------
    IF (@FullRefresh = 1)
        BEGIN
            INSERT INTO #dates (trade_date)
                SELECT DISTINCT I.trade_date
                    FROM vendor.ice_raw_settles I
                        JOIN CDW.ICE_Contracts C ON I.contract = C.Contract AND C.Vendor = 'ICE';

            INSERT INTO #pdates ([date])
                SELECT DISTINCT P.[date]
                    FROM vendor.platts_natural_gas P
                        JOIN CDW.ICE_Contracts C ON P.symbol_code = C.Contract AND C.Vendor = 'Platts'
                    WHERE P.[date] >= @MinHenryDate;

            SET @PowerChanged = 1;

            SELECT @IceNewWm = MAX(conduit_last_update)
                FROM vendor.ice_raw_settles;

            SELECT @PlattsNewWm = MAX(conduit_last_update)
                FROM vendor.platts_natural_gas;
        END
    ELSE
        BEGIN
            -- Seeks idx_ice_raw_settles_conduit_last_update. The clustered key
            -- (contract, trade_date, strip, ...) is carried in that index, so no lookup.
            INSERT INTO #changed (trade_date, strip, contract, conduit_last_update)
                SELECT I.trade_date, I.strip, I.contract, I.conduit_last_update
                    FROM vendor.ice_raw_settles I
                    WHERE I.conduit_last_update > DATEADD(HOUR, -@LookbackHours, @IceWm);

            -- 2a. Trade dates of changed rows that feed #base.
            INSERT INTO #dates (trade_date)
                SELECT DISTINCT ch.trade_date
                    FROM #changed ch
                        JOIN CDW.ICE_Contracts C ON ch.contract = C.Contract AND C.Vendor = 'ICE';

            -- 2b. A changed H (trade_date d, strip s) is carried forward into the -FP
            -- rows of later trade dates for strip s. That lasts until the next H
            -- settlement for s, and never past the end of the strip month: -FP needs a
            -- basis settlement for s, and basis stops settling during the roll.
            INSERT INTO #dates (trade_date)
                SELECT DISTINCT r.trade_date
                    FROM (
                            SELECT DISTINCT trade_date, strip
                                FROM #changed
                                WHERE contract = 'H'
                         ) h
                        OUTER APPLY (
                            SELECT TOP (1) n.trade_date AS next_td
                                FROM vendor.ice_raw_settles n
                                WHERE n.contract = 'H'
                                  AND n.strip = h.strip
                                  AND n.trade_date > h.trade_date
                                ORDER BY n.trade_date ASC
                        ) nx
                        JOIN vendor.ice_raw_settles r
                          ON r.strip = h.strip
                         AND r.contract <> 'H'
                         AND r.trade_date > h.trade_date
                         AND r.trade_date < CASE
                                                WHEN nx.next_td IS NOT NULL
                                                 AND nx.next_td < DATEADD(DAY, 1, EOMONTH(h.strip))
                                                    THEN nx.next_td
                                                ELSE DATEADD(DAY, 1, EOMONTH(h.strip))
                                            END;

            IF (EXISTS (
                    SELECT 1
                        FROM #changed
                        WHERE contract IN ('WZA', 'WZC')
               ))
                BEGIN
                    SET @PowerChanged = 1;
                END

            INSERT INTO #pdates ([date])
                SELECT DISTINCT P.[date]
                    FROM vendor.platts_natural_gas P
                        JOIN CDW.ICE_Contracts C ON P.symbol_code = C.Contract AND C.Vendor = 'Platts'
                    WHERE P.conduit_last_update > DATEADD(HOUR, -@LookbackHours, @PlattsWm)
                      AND P.[date] >= @MinHenryDate;

            -- A watermark only moves forward, and only to a value actually read.
            SELECT @IceNewWm = MAX(conduit_last_update)
                FROM #changed;

            SELECT @PlattsNewWm = MAX(P.conduit_last_update)
                FROM vendor.platts_natural_gas P
                WHERE P.conduit_last_update > DATEADD(HOUR, -@LookbackHours, @PlattsWm);

            IF (@IceNewWm IS NULL OR @IceNewWm < @IceWm)
                BEGIN
                    SET @IceNewWm = @IceWm;
                END

            IF (@PlattsNewWm IS NULL OR @PlattsNewWm < @PlattsWm)
                BEGIN
                    SET @PlattsNewWm = @PlattsWm;
                END
        END

    -- -------------------------------------------------------------------------
    -- 3. #base for the affected trade dates (V2's logic, scoped by #dates)
    -- -------------------------------------------------------------------------
    CREATE TABLE #base
    (
        Id INT IDENTITY(1, 1),
        trade_date DATE NOT NULL,
        strip DATE NOT NULL,
        settlement_price FLOAT,
        contract VARCHAR(8) NOT NULL,
        hub VARCHAR(150),
        product VARCHAR(150),
        product_id INT,
        strip_year INT,
        strip_month INT,
        strip_quarter INT,
        strip_half INT,
        season VARCHAR(150),
        season_label VARCHAR(150),
        season_group VARCHAR(150),
        ProductType VARCHAR(150),
        PRIMARY KEY (trade_date, contract, hub, product, Id)
    );

    INSERT INTO #base
    (
        trade_date, strip, settlement_price, contract, hub, product, product_id,
        strip_year, strip_month, strip_quarter, strip_half,
        season, season_label, season_group, ProductType
    )
    SELECT I.trade_date,
            I.strip,
            I.settlement_price,
            I.contract,
            I.hub,
            I.product,
            I.product_ID,
            YEAR(I.strip) AS strip_year,
            MONTH(I.strip) AS strip_month,
            DATEPART(QUARTER, I.strip) AS strip_quarter,
            CASE WHEN MONTH(I.strip) <= 6 THEN 1 ELSE 2 END AS strip_half,
            CASE
                WHEN MONTH(I.strip) IN (4,5,6,7,8,9,10) THEN 'Summer'
                ELSE 'Winter'
            END AS season,
            CASE
                WHEN MONTH(I.strip) IN (4,5,6,7,8,9,10) THEN
                    'Summer ' + RIGHT(CAST(YEAR(I.strip) AS VARCHAR), 2)
                WHEN MONTH(I.strip) IN (11,12) THEN
                    'Winter ' + RIGHT(CAST(YEAR(I.strip) AS VARCHAR), 2) + '/' + RIGHT(CAST(YEAR(I.strip) + 1 AS VARCHAR), 2)
                WHEN MONTH(I.strip) IN (1,2,3) THEN
                    'Winter ' + RIGHT(CAST(YEAR(I.strip) - 1 AS VARCHAR), 2) + '/' + RIGHT(CAST(YEAR(I.strip) AS VARCHAR), 2)
            END AS season_label,
            CASE
                WHEN MONTH(I.strip) IN (4,5,6,7,8,9,10) THEN
                    CAST(YEAR(I.strip) AS VARCHAR) + 'S'
                WHEN MONTH(I.strip) IN (11,12) THEN
                    CAST(YEAR(I.strip) AS VARCHAR) + 'W'
                WHEN MONTH(I.strip) IN (1,2,3) THEN
                    CAST(YEAR(I.strip) - 1 AS VARCHAR) + 'W'
            END AS season_group,
            I.ProductType
        FROM vendor.ice_raw_settles I
            JOIN CDW.ICE_Contracts C ON I.contract = C.Contract AND C.Vendor = 'ICE'
            JOIN #dates D ON D.trade_date = I.trade_date;

    CREATE INDEX IX_base_contract_strip_date ON #base (contract, strip, trade_date) INCLUDE (settlement_price);

    -- Henry Hub history. V2 read it from #base, which held every trade date. #base
    -- now holds only the affected ones, so read H from the source: the same rows
    -- (H joined to ICE_Contracts), limited to the strips and dates -FP can need.
    SELECT @MaxTradeDate = MAX(trade_date)
        FROM #base;

    SELECT I.trade_date, I.strip, I.settlement_price AS henry_price
        INTO #henry
        FROM vendor.ice_raw_settles I
            JOIN CDW.ICE_Contracts C ON I.contract = C.Contract AND C.Vendor = 'ICE'
        WHERE I.contract = 'H'
          AND I.trade_date <= @MaxTradeDate
          AND I.strip IN (
                SELECT DISTINCT strip
                    FROM #base
                    WHERE contract <> 'H'
                      AND ProductType = 'Gas'
              );

    CREATE CLUSTERED INDEX IX_henry ON #henry (strip, trade_date);

    -- Fixed-price conversion: basis (all gas contracts except H) + NYMEX Henry Hub (H).
    -- H expires ~3 business days before its strip month begins, but basis contracts keep
    -- settling for a few more days into the roll -- CROSS APPLY carries forward the last
    -- available H settlement for that strip instead of dropping those trailing rows.
    INSERT INTO #base
    (
        trade_date, strip, settlement_price, contract, hub, product, product_id,
        strip_year, strip_month, strip_quarter, strip_half,
        season, season_label, season_group, ProductType
    )
    SELECT b.trade_date,
            b.strip,
            b.settlement_price + h.henry_price,
            b.contract + '-FP',
            b.hub + ' Fixed Price',
            b.product,
            b.product_id,
            b.strip_year,
            b.strip_month,
            b.strip_quarter,
            b.strip_half,
            b.season,
            b.season_label,
            b.season_group,
            b.ProductType
        FROM #base b
            JOIN CDW.ICE_Contracts C ON b.contract + '-FP' = C.Contract AND C.Vendor = 'ICE-FP'
            CROSS APPLY (
                SELECT TOP 1 hh.henry_price
                    FROM #henry hh
                    WHERE hh.strip = b.strip
                      AND hh.trade_date <= b.trade_date
                    ORDER BY hh.trade_date DESC
            ) h
        WHERE b.contract <> 'H'
          AND b.ProductType = 'Gas';

    -- -------------------------------------------------------------------------
    -- 3-5. Output rows. Same CTE chain as V2. Platts is limited to #pdates, and
    -- Power Daily is produced only when a WZA/WZC row changed.
    -- -------------------------------------------------------------------------
    ;WITH Platts AS (
        SELECT P.[date] AS TradeDate,
                'Gas Daily' AS CalcType,
                'Day Ahead Platts Daily' AS label,
                P.symbol_code AS Contract,
                P.symbol_description AS Hub,
                NULL AS HubFront,
                NULL AS HubBack,
                P.mdc_description AS Product,
                NULL AS ProductFront,
                NULL AS ProductBack,
                NULL AS ProductId,
                NULL AS ProductIdFront,
                NULL AS ProductIdBack,
                NULL AS ContractFront,
                NULL AS ContractBack,
                P.daily_average AS Value,
                P.[date] AS StripFront,
                NULL AS StripBack,
                'Gas' AS ProductType
            FROM vendor.platts_natural_gas P
                JOIN CDW.ICE_Contracts C ON P.symbol_code = C.Contract AND C.Vendor = 'Platts'
                JOIN #pdates PD ON PD.[date] = P.[date]
            WHERE P.[date] >= @MinHenryDate
    ), ICE_daily AS (
        SELECT contract,
                strip,
                trade_date,
                settlement_price AS Value,
                hub,
                product,
                product_id,
                ProductType,
                ROW_NUMBER() OVER (PARTITION BY contract, strip ORDER BY trade_date DESC) AS rn
            FROM vendor.ice_raw_settles
            WHERE @PowerChanged = 1
              AND strip < DATEADD(DAY, 15, trade_date)
              AND strip > trade_date
              AND contract IN ('WZA','WZC') --power daily
    ), ICE_daily_Final AS (
        SELECT NULL AS trade_date,
                'Power Daily' AS calc_type, 'Day Ahead ICE Daily' AS label, contract, hub, NULL AS hub_front, NULL AS hub_back, product, NULL AS product_front, NULL AS product_back, product_ID, NULL AS product_ID_front, NULL AS product_ID_back, NULL AS contract_front, NULL AS contract_back, Value, strip AS strip_front, NULL AS strip_back, ProductType
            FROM ICE_daily
            WHERE rn = 1
    ),
    tenors AS (
        SELECT trade_date,
                contract,
                hub,
                product,
                product_ID,
                strip,
                settlement_price,
                'Tenor' AS calc_type,
                FORMAT(strip, 'MMMyy') AS label,
                ProductType
            FROM #base
    ),
    cal_avg AS (
        SELECT trade_date,
                contract,
                hub,
                product,
                product_ID,
                strip_year,
                AVG(settlement_price) AS avg_price,
                'CAL' AS calc_type,
                'CAL-' + CAST(strip_year AS VARCHAR) AS label,
                COUNT(*) AS months_count,
                MIN(strip) AS strip_front,
                MAX(strip) AS strip_back,
                ProductType
            FROM #base
            GROUP BY trade_date, contract, hub, product, product_ID, strip_year, ProductType
    ),
    quarter_avg AS (
        SELECT trade_date,
                contract,
                hub,
                product,
                product_ID,
                strip_year,
                strip_quarter,
                AVG(settlement_price) AS avg_price,
                'Quarter' AS calc_type,
                'Q' + CAST(strip_quarter AS VARCHAR) + '-' + CAST(strip_year AS VARCHAR) AS label,
                COUNT(*) AS months_count,
                MIN(strip) AS strip_front,
                MAX(strip) AS strip_back,
                ProductType
            FROM #base
            GROUP BY trade_date, contract, hub, product, product_ID, strip_year, strip_quarter, ProductType
    ),
    season_avg AS (
        SELECT trade_date,
                contract,
                hub,
                product,
                product_ID,
                season_group,
                season_label,
                AVG(settlement_price) AS avg_price,
                'Season' AS calc_type,
                season_label AS label,
                COUNT(1) AS months_count,
                MIN(strip) AS strip_front,
                MAX(strip) AS strip_back,
                ProductType
            FROM #base
            GROUP BY trade_date, contract, hub, product, product_ID, season_group, season_label, ProductType
    ),
    combined AS (
        SELECT trade_date, 'Tenor' AS calc_type, label, contract, hub, NULL AS hub_front, NULL AS hub_back, product, NULL AS product_front, NULL AS product_back, product_ID, NULL AS product_ID_front, NULL AS product_ID_back, NULL AS contract_front, NULL AS contract_back, settlement_price AS value, strip AS strip_front, NULL AS strip_back, ProductType
            FROM tenors
        UNION ALL
        SELECT trade_date, 'CAL' AS calc_type, label, contract, hub, NULL, NULL, product, NULL, NULL, product_ID, NULL, NULL, NULL, NULL, avg_price, strip_front, strip_back, ProductType
            FROM cal_avg
        UNION ALL
        SELECT trade_date, 'Quarter' AS calc_type, label, contract, hub, NULL, NULL, product, NULL, NULL, product_ID, NULL, NULL, NULL, NULL, avg_price, strip_front, strip_back, ProductType
            FROM quarter_avg
        UNION ALL
        SELECT trade_date, 'Season' AS calc_type, label, contract, hub, NULL, NULL, product, NULL, NULL, product_ID, NULL, NULL, NULL, NULL, avg_price, strip_front, strip_back, ProductType
            FROM season_avg
        UNION ALL
        SELECT *
            FROM ICE_daily_Final
        UNION ALL
        SELECT *
            FROM Platts
    ),
    Final AS (
        SELECT trade_date TradeDate,
                calc_type CalcType,
                CAST(label AS VARCHAR(50)) Label,
                contract Contract,
                hub Hub,
                hub_front HubFront,
                hub_back HubBack,
                product Product,
                product_front ProductFront,
                product_back ProductBack,
                product_id ProductId,
                product_ID_front ProductIdFront,
                product_ID_back ProductIdBack,
                contract_front ContractFront,
                contract_back ContractBack,
                value Value,
                strip_front StripFront,
                strip_back StripBack,
                CAST(FORMAT(trade_date, 'MMM-dd') AS VARCHAR(50)) AS TradeDate_MMM_dd,
                ProductType
            FROM combined
    )
    SELECT DISTINCT TradeDate,
            CalcType,
            Label,
            Contract,
            Hub,
            HubFront,
            HubBack,
            Product,
            ProductFront,
            ProductBack,
            ProductId,
            ProductIdFront,
            ProductIdBack,
            ContractFront,
            ContractBack,
            Value,
            StripFront,
            StripBack,
            TradeDate_MMM_dd,
            ProductType,
            @LastUpdated LastUpdated
        INTO #Final
        FROM Final;

    -- -------------------------------------------------------------------------
    -- 6. Swap the affected slices and move the watermarks, atomically
    -- -------------------------------------------------------------------------
    BEGIN TRAN;

        IF (@FullRefresh = 1)
            BEGIN
                TRUNCATE TABLE CDW.ICE_Gas_Forwards_V2;
            END
        ELSE
            BEGIN
                DELETE T
                    FROM CDW.ICE_Gas_Forwards_V2 T
                        JOIN #dates D ON D.trade_date = T.TradeDate
                    WHERE T.CalcType IN ('Tenor', 'CAL', 'Quarter', 'Season');
                SET @Deleted += @@ROWCOUNT;

                DELETE T
                    FROM CDW.ICE_Gas_Forwards_V2 T
                        JOIN #pdates PD ON PD.[date] = T.TradeDate
                    WHERE T.CalcType = 'Gas Daily';
                SET @Deleted += @@ROWCOUNT;

                IF (@PowerChanged = 1)
                    BEGIN
                        DELETE FROM CDW.ICE_Gas_Forwards_V2
                            WHERE TradeDate IS NULL
                              AND CalcType = 'Power Daily';
                        SET @Deleted += @@ROWCOUNT;
                    END
            END

        INSERT INTO CDW.ICE_Gas_Forwards_V2
        (
            TradeDate, CalcType, Label, Contract, Hub, HubFront, HubBack,
            Product, ProductFront, ProductBack, ProductId, ProductIdFront, ProductIdBack,
            ContractFront, ContractBack, Value, StripFront, StripBack,
            TradeDate_MMM_dd, ProductType, LastUpdated
        )
        SELECT TradeDate, CalcType, Label, Contract, Hub, HubFront, HubBack,
                Product, ProductFront, ProductBack, ProductId, ProductIdFront, ProductIdBack,
                ContractFront, ContractBack, Value, StripFront, StripBack,
                TradeDate_MMM_dd, ProductType, LastUpdated
            FROM #Final;
        SET @Inserted = @@ROWCOUNT;

        -- A NULL new watermark means the source was empty; keep the row absent so
        -- the next run is a full refresh again.
        IF (@IceNewWm IS NOT NULL)
            BEGIN
                MERGE CDW.SyncWatermark AS w
                USING (SELECT @IceWmName AS SyncName, @IceNewWm AS LastModifiedAtUtc) AS s
                   ON w.SyncName = s.SyncName
                 WHEN MATCHED THEN UPDATE SET LastModifiedAtUtc = s.LastModifiedAtUtc, UpdatedAt = GETDATE()
                 WHEN NOT MATCHED THEN INSERT (SyncName, LastModifiedAtUtc) VALUES (s.SyncName, s.LastModifiedAtUtc);
            END

        IF (@PlattsNewWm IS NOT NULL)
            BEGIN
                MERGE CDW.SyncWatermark AS w
                USING (SELECT @PlattsWmName AS SyncName, @PlattsNewWm AS LastModifiedAtUtc) AS s
                   ON w.SyncName = s.SyncName
                 WHEN MATCHED THEN UPDATE SET LastModifiedAtUtc = s.LastModifiedAtUtc, UpdatedAt = GETDATE()
                 WHEN NOT MATCHED THEN INSERT (SyncName, LastModifiedAtUtc) VALUES (s.SyncName, s.LastModifiedAtUtc);
            END

    COMMIT TRAN;

    SELECT @TradeDates = COUNT(*)
        FROM #dates;

    SELECT @PlattsDates = COUNT(*)
        FROM #pdates;

    PRINT CONCAT('USP_SYNC_ICE_Gas_Forwards_V3: ',
                 CASE WHEN @FullRefresh = 1 THEN 'FULL' ELSE 'incremental' END,
                 ' refresh; trade dates ', @TradeDates,
                 ', Platts dates ', @PlattsDates,
                 ', power daily ', CASE WHEN @PowerChanged = 1 THEN 'rebuilt' ELSE 'unchanged' END,
                 '; deleted ', @Deleted, ', inserted ', @Inserted, ' rows.');

    DROP TABLE IF EXISTS #changed;
    DROP TABLE IF EXISTS #dates;
    DROP TABLE IF EXISTS #pdates;
    DROP TABLE IF EXISTS #base;
    DROP TABLE IF EXISTS #henry;
    DROP TABLE IF EXISTS #Final;
END
GO
