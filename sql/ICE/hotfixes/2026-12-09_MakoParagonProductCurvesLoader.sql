USE [Mako];
GO

-- =============================================================================
-- 2026-12-09_MakoParagonProductCurvesLoader.sql
-- Target: ARMH-OPSDB01 / Mako.  CREATE OR ALTER of paragon.process_product_curves_loader.
-- It runs as DLP post-run steps 11 (CME), 23 (EvolutionMarkets) and 29 (ICE), and is also
-- called from elsewhere, about 8 times a night. It produces the same rows as the
-- version in prod on 2026-12-09.
--
-- WHY. Every run took 16-26 minutes (vendor.ICE_Loader_Log, 'Paragon Curves Loader').
-- Measured 2026-12-09 with read-only queries against prod:
--   * MERGE 1 source: about 30 s, 1,373,630 rows. Every matched row was UPDATEd on every
--     run. Only 18 of them actually changed, and 771 were new. The source is FLOAT and
--     the columns are DECIMAL(9,4), so a plain compare never matches. The update now
--     runs only when a value differs AFTER conversion to the column's type, which is
--     exactly what the UPDATE would store. So the rows end up the same.
--   * Part 2 ("Chris A. request #2", the IsTempFix insert-only MERGE): the source took
--     154-412 s to produce 6,630 rows. Only the last 7 days of H trade dates can reach
--     its output, but it read the full history of contracts H/TWB/HEN/TGB/SON several
--     times. Every CTE now reads one slice (irs): those 5 contracts, trade_date >=
--     MAX(H trade_date) - 7. Every join in the original is on trade_date equal to one of
--     those dates, so the slice changes nothing. Verified against prod: 6,630 rows each,
--     0 differences, value-exact, 1 s vs 412 s.
--
-- REMOVED (dead code only): the commented-out "Archive" copy of part 2, the commented-out
-- v_OX_Canadian_Crude_Oil_Settles_PPC query, and an empty "TEST DATA" comment block.
--
-- LAYOUT. The part-1 body above "Chris A. request #2" is copied VERBATIM from prod's
-- sys.sql_modules and keeps its original layout, so it can be diffed with the live proc.
-- Only the WHEN MATCHED clause differs. Part 2 is new and follows the house layout.
--
-- NOT CHANGED, deliberately (kept identical to prod):
--   * IsPromptAdded is still not updated on matched rows.
--   * PG_South still reads the target before the MERGE, so it lags 'PGE Topock' by one run.
--   * Evolution_Markets_Consumers_Phys_Index still scans ice_raw_settles by product_id
--     (444, no index, about 10 s). Today only contract NMC carries that product.
--
-- DEPLOY: running this script alters a proc in Mako, so it is a PRODUCTION WRITE. The
-- owner runs it. Run it between 06:00 and 20:59, when the proc returns at once, so that
-- no run is in flight.
-- =============================================================================

--EXEC [paragon].[process_product_curves_loader]
-- 1/26 Topock fix
CREATE OR ALTER PROCEDURE [paragon].[process_product_curves_loader]
AS
BEGIN

	IF (DATEPART(HOUR, GETDATE()) BETWEEN 6 AND 20)
		RETURN 0;

	DECLARE @LogId INT
	EXEC vendor.usp_ICE_Loader_Log_Start @StepName = 'Paragon Curves Loader', @LogId = @LogId OUTPUT

    set NOCOUNT ON;
    set xact_abort on;
    BEGIN TRAN;
        WITH seasonal_strip AS (
            SELECT * FROM (
                VALUES
                ('Summer', 0, 4),
                ('Summer', 0, 5),
                ('Summer', 0, 6),
                ('Summer', 0, 7),
                ('Summer', 0, 8),
                ('Summer', 0, 9),
                ('Summer', 0, 10),
                ('Winter', 0, 11),
                ('Winter', 0, 12),
                ('Winter', 1, 1),
                ('Winter', 1, 2),
                ('Winter', 1, 3)
            ) AS s (term, year_offset, month)
        ),
		Business_Date AS (
			SELECT	date, 
					(SELECT MAX(date) FROM calendar.daily_calendar WHERE date < d.date AND business_day = 1 AND platts_us_holiday = 0) prev_business_date,
					(SELECT MIN(date) FROM calendar.daily_calendar WHERE date > d.date AND business_day = 1 AND platts_us_holiday = 0) next_business_date
				FROM calendar.daily_calendar d
		),
        Henry_NYMEX_ng_forecast AS (
            SELECT
            trade_date,
            strip,
            settle settlement_price,
            contract
            FROM vendor.cme_nymex_futures				 
            WHERE product_symbol = 'NG' AND CAST(trade_date AS DATE) < CAST(GETDATE() AS DATE)
			UNION
			SELECT
            D.next_business_date trade_date,
            F.strip,
            F.settle settlement_price,
            F.contract
            FROM vendor.cme_nymex_futures F
				 JOIN Business_Date D ON F.trade_date = D.date
            WHERE F.product_symbol = 'NG' AND D.next_business_date = CAST(GETDATE() AS DATE)
        ),        
		season_average_trade_1 AS (
            SELECT
                e.instrument_name,
                e.business_date AS trade_date,
                c.parent_ice_basis AS contract,
                e.seasonality,
                AVG(e.average) AS evo_average,
                AVG(h.settlement_price) AS NYMEX_average,
                MAX(e.strip) AS max_strip_date,
                CASE
                    WHEN e.seasonality IN ('Winter', 'Summer') THEN 1
                    WHEN e.seasonality = 'Prompt' THEN 2
                    ELSE 3
                END AS Priority,
                ROW_NUMBER() OVER
                (
                    PARTITION BY e.business_date, e.instrument_name, c.parent_ice_basis
                    ORDER BY
                        CASE
                            WHEN e.seasonality IN ('Winter', 'Summer') THEN 1
                            WHEN e.seasonality = 'Prompt' THEN 2
                            ELSE 3
                        END ASC,
                        MAX(e.strip) DESC
                ) AS RN
            FROM vendor.evolution_markets_timeseries AS e
            INNER JOIN paragon.child_curves AS c
                ON e.instrument_name = c.evo_markets
            INNER JOIN Henry_NYMEX_ng_forecast AS h
                ON e.business_date = h.trade_date
               AND h.strip = e.strip
            WHERE e.seasonality IN ('Winter', 'Summer', 'Prompt')
            GROUP BY
                e.instrument_name,
                e.seasonality,
                e.business_date,
                c.parent_ice_basis
        ),		
		season_average_trade AS (
			SELECT instrument_name,
                   trade_date,
                   seasonality,
                   contract,
                   evo_average,
                   NYMEX_average,
                   max_strip_date,
                   Priority
				FROM season_average_trade_1
				WHERE RN = 1
		),

        ng_forecast AS (
            SELECT
            s.instrument_name,
            h.trade_date,
            h.strip,
            sea.term,
            s.max_strip_date,
            s.contract,
            CASE WHEN h.strip > s.max_strip_date THEN (s.evo_average/s.NYMEX_average) * h.settlement_price
            ELSE e.average END AS price_forecast,
                CASE WHEN h.strip > s.max_strip_date THEN 1
                ELSE 0 END AS priced_by_broker
                    FROM Henry_NYMEX_ng_forecast h
                    LEFT JOIN seasonal_strip sea
                    ON MONTH(h.strip) = sea.month
                    INNER JOIN season_average_trade s ON h.trade_date = s.trade_date --AND sea.[term] = s.seasonality
                    LEFT JOIN vendor.evolution_markets_timeseries e
                    ON e.instrument_name = s.instrument_name
                    AND e.business_date = h.trade_date
                    AND e.strip = h.strip
                    -- this is just 5 years out from last evo_markets strip date
                    WHERE h.strip <= DATEADD(MONTH,
                        1,
                        DATEADD(
                            YEAR, 5, (SELECT MAX(max_strip_date) FROM season_average_trade)))

                ),
				NYMEX_CAD_WTI_CMA_BDO AS (
					SELECT	i.trade_date curve_date,					
							CAST(ROUND( m.settlement_price * i.settlement_price * 6.2928,4) AS DECIMAL(9, 4)) curve_value,					
							i.strip delivery_period,
							CAST(ROUND( m.settlement_price * i.settlement_price * 6.2928,4) AS DECIMAL(9, 4)) dlvy_price,					
							'NYMEX CAD WTI CMA BDO' mp_product, 
							'F' risk_factor,
							'ARM FORWARDS' source_system	
					FROM	Mako.vendor.ice_raw_settles i
							JOIN Business_Date BD ON i.trade_date = BD.date
							JOIN mako.molecule.settlements m ON BD.prev_business_date = m.trade_date AND i.strip = m.strip
					WHERE i.contract = 'R' AND  m.curve_id = 'M.UZEE' AND i.trade_date > '2023-09-01'
				),
				EOX_Implied_Topock_1 AS (
				SELECT *, DATEFROMPARTS(contract_year, contract_month, 1) AS strip
					FROM Mako.vendor.eox_gas_monthly
					WHERE market_code IN ( 'HS', 'BV' )
				), 					
				EOX_Implied_Topock_2 AS (
					SELECT DISTINCT trade_date, strip, prompt, expiration_date
						FROM Mako.vendor.ice_raw_settles
						WHERE contract = 'H'
				),
				EOX_Implied_Topock_3 AS (
					SELECT a.date,
						   a.strip,
						   a.market_code "EOX Socal code",
						   a.market "EOX Socal market",
						   a.region "EOX Socal region",
						   a.mid AS "SOCAL",
						   b.market_code "EOX PGE-Topock code",
						   b.market "EOX PGE-Topock market",
						   b.region "EOX PGE-Topock region",
						   b.mid AS "PGE - Topock",
						   b.mid - a.mid AS "Implied Topock Diff",
						   c.expiration_date "HH LD1 Exp",
						   c.prompt
					FROM EOX_Implied_Topock_1 a
						LEFT JOIN EOX_Implied_Topock_1 b ON a.date = b.date AND a.strip = b.strip AND b.market_code = 'HS'
						JOIN EOX_Implied_Topock_2 c ON a.date = c.trade_date AND a.strip = c.strip AND c.expiration_date IS NOT NULL
					WHERE a.market_code = 'BV' AND a.date <= CONVERT(DATE, GETDATE())
				),
				EOX_Implied_Topock_Final AS (
					SELECT date curve_date,
						   [Implied Topock Diff] curve_value,
						   strip delivery_period,
						   [Implied Topock Diff] dlvy_price,
						   'EOX Implied Topock Diff' mp_product,
						   'B' risk_factor,
						   'ARM FORWARDS' source_system,
						   NULL parent_ice_basis,
						   NULL basis_price,
						   NULL hub_price,
						   NULL fwdmonth,
						   NULL adjustment,
						   NULL priced_by_broker,
						   NULL seasonality
					FROM EOX_Implied_Topock_3
					WHERE date >= '2024-01-26' -- Hard-coded date, since Paragon cannot load curvers from prior dates
				),				
				OX_Canadian_Crude_Oil_Settles_Base AS (
					SELECT ReportDate curve_date, TERM, Mn, Yr, MSW, PSO, MD, CSW, USDCAD
					FROM 
					(
						SELECT DISTINCT ReportDate, Product, Value, TERM,
								CASE 
									WHEN CHARINDEX('-', TERM) = 4 THEN LEFT(TERM, 3) 
									WHEN CHARINDEX('-', TERM) = 3 THEN RIGHT(TERM, 3)  
								END Mn,
								CASE 
									WHEN CHARINDEX('-', TERM) = 4 THEN RIGHT(TERM, 2) 
									WHEN CHARINDEX('-', TERM) = 3 THEN LEFT(TERM, 2)  
								END Yr
							FROM vendor.v_One_Exchange_Settles
							WHERE Product IN ('MSW', 'PSO', 'MD', 'CSW', 'USDCAD') AND LEN(TERM) = 6 AND TERM NOT LIKE 'CAL%' AND ReportDate >= '2026-01-01'
					) src
					PIVOT 
					(
						SUM(Value) FOR Product IN (MSW, PSO, MD, CSW, USDCAD)
					) P
				),
				OX_Canadian_Crude_Oil_Settles AS (
				SELECT curve_date, MSW, PSO, USDCAD, Term,
					DATEFROMPARTS(
						2000 + CAST(Yr AS INT),
						CASE Mn
							WHEN 'Jan' THEN 1
							WHEN 'Feb' THEN 2
							WHEN 'Mar' THEN 3
							WHEN 'Apr' THEN 4
							WHEN 'May' THEN 5
							WHEN 'Jun' THEN 6
							WHEN 'Jul' THEN 7
							WHEN 'Aug' THEN 8
							WHEN 'Sep' THEN 9
							WHEN 'Oct' THEN 10
							WHEN 'Nov' THEN 11
							WHEN 'Dec' THEN 12
						END
					,1) delivery_period,
					ROUND(MSW * USDCAD / 0.15891, 5) [MSW Diff CAD/M3],
					ROUND( PSO * USDCAD / 0.15891, 5) [PSO Diff CAD/M3],
					ROUND(MD  * USDCAD / 0.15891, 5) [MD Diff CAD/M3],
					ROUND(CSW * USDCAD / 0.15891, 5) [CSW Diff CAD/M3]
				FROM  OX_Canadian_Crude_Oil_Settles_Base
				WHERE MSW IS NOT NULL
					  AND PSO IS NOT NULL
					  AND MD IS NOT NULL
					  AND CSW IS NOT NULL
					  AND USDCAD IS NOT NULL
				),
				OX_Canadian_Crude_Oil_Settles_Final AS (
					SELECT	curve_date,
							[MSW Diff CAD/M3] curve_value,
							delivery_period,
							[MSW Diff CAD/M3] dlvy_price,
							'MSW Diff CAD/M3' mp_product,
							'B' risk_factor,
							'ARM FORWARDS' source_system
						FROM OX_Canadian_Crude_Oil_Settles
					UNION
					SELECT	curve_date,
							[PSO Diff CAD/M3] curve_value,
							delivery_period,
							[PSO Diff CAD/M3] dlvy_price,
							'PSO Diff CAD/M3' mp_product,
							'B' risk_factor,
							'ARM FORWARDS' source_system
						FROM OX_Canadian_Crude_Oil_Settles
					UNION
					SELECT
						curve_date,
						[MD Diff CAD/M3] curve_value,
						delivery_period,
						[MD Diff CAD/M3] dlvy_price,
						'MD Diff CAD/M3' mp_product,
						'B' risk_factor,
						'ARM FORWARDS' source_system
					FROM OX_Canadian_Crude_Oil_Settles
					UNION
					SELECT
						curve_date,
						[CSW Diff CAD/M3] curve_value,
						delivery_period,
						[CSW Diff CAD/M3] dlvy_price,
						'CSW Diff CAD/M3' mp_product,
						'B' risk_factor,
						'ARM FORWARDS' source_system
					FROM OX_Canadian_Crude_Oil_Settles
				),
				EOX_Addl AS (
					SELECT	
						date curve_date,
						mid curve_value,
						DATEFROMPARTS(contract_year, contract_month, 1) delivery_period,
						mid dlvy_price,
						CASE 
							WHEN market_code = 'HF' THEN 'Pine Prairie' 
							WHEN market_code = 'CR' THEN 'Lebanon' 
							ELSE NULL
						END mp_product,
						'B' risk_factor,
						'ARM FORWARDS' source_system
					FROM Mako.vendor.eox_gas_monthly
					WHERE 
						(market_code = 'HF' AND date >= '2024-09-26') OR
						(market_code = 'CR' AND date >= '2025-02-26')
				),
				-- Added on 4/16/2025. Chris A. request.
				TGP_Z0_HSC_AVG_ice AS (	
					SELECT	contract, trade_date, expiration_date, hub, product, strip, 
							DATEFROMPARTS(YEAR(strip), MONTH(strip), 1) AS strip_1, settlement_price,
							DATEFROMPARTS(YEAR(trade_date), MONTH(trade_date), 1) trade_date_1,
							MONTH(trade_date) trade_date_m, MONTH(strip) strip_m, DATEADD(day, 1, trade_date) trade_date_day_1
						FROM Mako.vendor.ice_raw_settles
						WHERE contract IN ('TZR', 'UCS', 'H', 'HXS', 'TZZ') AND trade_date >= '2025-01-01'
				),
				TGP_Z0_HSC_AVG_settles AS (
					SELECT contract, trade_date, trade_date_1, hub, product, strip_1 AS strip, AVG(settlement_price) as settlement_price
						FROM TGP_Z0_HSC_AVG_ice
						WHERE contract IN ('TZR', 'UCS') AND strip >= trade_date_day_1 AND trade_date_m = strip_m
						GROUP BY contract, trade_date, trade_date_1, hub, product, strip_1
				),
				NYMEX_HH_LD1 AS (
					SELECT strip, settlement_price
						FROM TGP_Z0_HSC_AVG_ice
						WHERE contract = 'H' AND trade_date = expiration_date 
				),
				tzr_ucs_forwards as (
					SELECT a.trade_date, a.strip, ROUND((a.settlement_price + b.settlement_price)/ 2,5) curve_value, a.trade_date_m, a.strip_m
						FROM	TGP_Z0_HSC_AVG_ice a
								JOIN TGP_Z0_HSC_AVG_ice b on a.trade_date = b.trade_date and a.strip = b.strip
						WHERE a.contract = 'HXS' and b.contract = 'TZZ'
				),
				TGP_Z0_HSC_AVG_Final_Union AS (
					SELECT t.trade_date, t.strip, ROUND(((t.settlement_price + u.settlement_price)/ 2) - a.settlement_price, 5) curve_value
						FROM
							TGP_Z0_HSC_AVG_settles t
							JOIN TGP_Z0_HSC_AVG_settles u ON t.trade_date = u.trade_date AND t.strip = u.strip
							JOIN NYMEX_HH_LD1 a on a.strip = t.trade_date_1
						WHERE t.contract = 'TZR' AND u.contract = 'UCS'
					UNION
					SELECT trade_date, strip, curve_value
						FROM tzr_ucs_forwards
						WHERE trade_date_m <> strip_m
				),
				TGP_Z0_HSC_AVG_Final AS (
					SELECT DISTINCT
							trade_date curve_date,
							curve_value,
							strip delivery_period,
							curve_value dlvy_price,
							'TGP Z0, HSC AVG' mp_product,
							'B' risk_factor,
							'ARM FORWARDS' source_system
						FROM TGP_Z0_HSC_AVG_Final_Union
				),
				PG_South AS (
					SELECT 
						curve_date,
						curve_value,
						delivery_period,
						dlvy_price,
						'PG South' mp_product,
						risk_factor,
						source_system,
						parent_ice_basis,
						basis_price,
						hub_price,
						PhysPremium,
						fwdmonth,
						adjustment,
						priced_by_broker,
						seasonality
					FROM mako.paragon.process_product_curves
					WHERE mp_product = 'PGE Topock'
				),
				Evolution_Markets_Consumers_Phys_Index AS (
					SELECT
						b.trade_date                            AS curve_date,
						a.average                               AS consumers_spread_mich,
						b.settlement_price                      AS mich_basis,
						b.strip                                 AS delivery_period,
						a.average + b.settlement_price          AS consumers_spread_nymex,
						'Consumers Phys Index'                  AS mp_product,
						'B'                                     AS risk_factor,
						'ARM FORWARDS'                          AS source_system,
						a.seasonality,
						'NMC'                                   AS parent_ice_basis
					FROM Mako.vendor.ice_raw_settles b
					LEFT JOIN (
						SELECT business_date, strip, instrument_name, average, seasonality
						FROM Mako.vendor.evolution_markets_timeseries
						WHERE instrument_name = 'Consumers Phys Index(Priced Off Mich IF)'
					) a
						ON  a.business_date    = b.trade_date
						AND a.strip            = b.strip
						AND a.instrument_name  = 'Consumers Phys Index(Priced Off Mich IF)'
					WHERE b.product_id = '444'
				),
				Evolution_Markets_Consumers_Phys_Index_max AS (
					SELECT
						curve_date,
						MONTH(delivery_period)        AS month,
						delivery_period,
						consumers_spread_mich         AS consumers_spread_mich_extend
					FROM (
						SELECT
							curve_date,
							delivery_period,
							consumers_spread_mich,
							ROW_NUMBER() OVER (
								PARTITION BY curve_date, MONTH(delivery_period)
								ORDER BY delivery_period DESC
							) AS rn
						FROM Evolution_Markets_Consumers_Phys_Index
						WHERE consumers_spread_mich IS NOT NULL
					) z
					WHERE rn = 1
				),
				Evolution_Markets_Consumers_Phys_Index_final AS (
					SELECT
						a.curve_date,
						a.consumers_spread_mich,
						a.mich_basis,
						a.delivery_period,
						a.consumers_spread_nymex,
						a.mp_product,
						a.risk_factor,
						a.source_system,
						a.seasonality,
						a.parent_ice_basis,
						b.consumers_spread_mich_extend
					FROM Evolution_Markets_Consumers_Phys_Index a
					LEFT JOIN Evolution_Markets_Consumers_Phys_Index_max b
						ON a.curve_date = b.curve_date
						AND MONTH(a.delivery_period) = b.month
				),
				Evolution_Markets_Consumers_Phys_Index_Final_V2 AS (		-- Added on 2024-06-12 with Chris Acosta
					SELECT	curve_date,
						consumers_spread_mich,
						CASE WHEN consumers_spread_mich IS NOT NULL THEN NULL ELSE consumers_spread_mich_extend END AS consumers_spread_mich_extended,
						mich_basis,
						COALESCE(consumers_spread_mich + mich_basis,consumers_spread_mich_extend + mich_basis ) AS curve_value,
						delivery_period,
						COALESCE(consumers_spread_mich + mich_basis,consumers_spread_mich_extend + mich_basis ) AS dlvy_price,
						mp_product,
						risk_factor,
						source_system,
						parent_ice_basis,
						NULL basis_price,
						NULL hub_price,
						NULL fwdmonth,
						NULL adjustment,
						NULL priced_by_broker,
						seasonality,
						0 IsPromptAdded
					FROM Evolution_Markets_Consumers_Phys_Index_final

				)


                MERGE INTO paragon.process_product_curves dst
                    USING (
                        SELECT
                        -- Paragon curve items. Can't be null
                        ng.trade_date curve_date,
                        ng.price_forecast curve_value,
                        ng.strip delivery_period,
                        ng.price_forecast dlvy_price,
                        c.mp_product,
                        c.risk_factor,
                        c.source_system,
                        -- ***
                        ng.contract parent_ice_basis,
                        NULL basis_price,
                        NULL hub_price,
                        MONTH(ng.strip) fwdmonth,
                        NULL adjustment,
                        ng.priced_by_broker,
                        ng.term seasonality,
						1 IsPromptAdded
                        FROM ng_forecast ng
                        INNER JOIN paragon.child_curves c
                        ON ng.contract = c.parent_ice_basis
                        AND ng.instrument_name = c.evo_markets
                        WHERE ng.price_forecast IS NOT NULL
                        --data prior to 5/31 sometimes had null values.
                        --this was due to an error in the parse statement from the Evo Markets loader.
						--AND c.mp_product NOT IN ('PGE Topock', 'Socal Topock')	-- Removed on 1/26/2024 and replaced with EOX_Implied_Topock_Final logic
						AND c.mp_product NOT IN ('Socal Topock')	-- Modified on 9/30/2025

						UNION ALL

						SELECT	curve_date,
								curve_value,
								delivery_period,
								dlvy_price,
								mp_product,
								risk_factor,
								source_system,
								NULL parent_ice_basis,
								NULL basis_price,
								NULL hub_price,
								NULL fwdmonth,
								NULL adjustment,
								NULL priced_by_broker,
								NULL seasonality,
								0 IsPromptAdded
							FROM NYMEX_CAD_WTI_CMA_BDO

						UNION ALL

						SELECT	curve_date,
								curve_value,
								delivery_period,
								dlvy_price,
								mp_product,
								risk_factor,
								source_system,
								null parent_ice_basis,
								null basis_price,
								null hub_price,
								null fwdmonth,
								null adjustment,
								null priced_by_broker,
								null seasonality,
								0 IsPromptAdded
							FROM EOX_Implied_Topock_Final

						UNION ALL

						SELECT	curve_date,
								curve_value,
								delivery_period,
								dlvy_price,
								mp_product,
								risk_factor,
								source_system,
								parent_ice_basis,
								null basis_price,
								null hub_price,
								null fwdmonth,
								null adjustment,
								null priced_by_broker,
								seasonality,
								0 IsPromptAdded
							FROM Evolution_Markets_Consumers_Phys_Index_Final_V2
							WHERE dlvy_price IS NOT NULL

						UNION ALL

						SELECT	curve_date,
								curve_value,
								delivery_period,
								dlvy_price,
								'Wash_10' mp_product,
								risk_factor,
								source_system,
								parent_ice_basis,
								null basis_price,
								null hub_price,
								null fwdmonth,
								null adjustment,
								null priced_by_broker,
								seasonality,
								0 IsPromptAdded
							FROM Evolution_Markets_Consumers_Phys_Index_Final_V2
							WHERE dlvy_price IS NOT NULL

						UNION ALL

						SELECT	curve_date,
								curve_value,
								delivery_period,
								dlvy_price,
								mp_product,
								risk_factor,
								source_system,
								NULL parent_ice_basis,
								NULL basis_price,
								NULL hub_price,
								NULL fwdmonth,
								NULL adjustment,
								NULL priced_by_broker,
								NULL seasonality,
								0 IsPromptAdded
							FROM OX_Canadian_Crude_Oil_Settles_Final

						UNION ALL

						SELECT	curve_date,
								curve_value,
								delivery_period,
								dlvy_price,
								mp_product,
								risk_factor,
								source_system,
								NULL parent_ice_basis,
								NULL basis_price,
								NULL hub_price,
								NULL fwdmonth,
								NULL adjustment,
								NULL priced_by_broker,
								NULL seasonality,
								0 IsPromptAdded
							FROM EOX_Addl

						UNION ALL

						SELECT	curve_date,
								curve_value,
								delivery_period,
								dlvy_price,
								mp_product,
								risk_factor,
								source_system,
								NULL parent_ice_basis,
								NULL basis_price,
								NULL hub_price,
								NULL fwdmonth,
								NULL adjustment,
								NULL priced_by_broker,
								NULL seasonality,
								0 IsPromptAdded
							FROM TGP_Z0_HSC_AVG_Final

						UNION ALL

						SELECT	curve_date,
								curve_value,
								delivery_period,
								dlvy_price,
								mp_product,
								risk_factor,
								source_system,
								NULL parent_ice_basis,
								NULL basis_price,
								NULL hub_price,
								NULL fwdmonth,
								NULL adjustment,
								NULL priced_by_broker,
								NULL seasonality,
								0 IsPromptAdded
							FROM PG_South

						UNION ALL

						select 
								trade_date curve_date,
								settlement_price curve_value,
								strip delivery_period,
								settlement_price dlvy_price,
								'WTI (T) Nymex Penultimate'	mp_product,
								'F' risk_factor,
								'ARM FORWARDS' source_system,
								NULL parent_ice_basis,
								NULL basis_price,
								NULL hub_price,
								NULL fwdmonth,
								NULL adjustment,
								NULL priced_by_broker,
								NULL seasonality,
								0 IsPromptAdded
						from Mako.vendor.ice_raw_settles
						where contract = 'T' 

						UNION ALL

						SELECT 
							trade_date curve_date,
							settle curve_value,
							strip delivery_period,
							settle dlvy_price,
							product_description mp_product,
							'B' risk_factor,
							'ARM FORWARDS' source_system,
							null parent_ice_basis,
							null basis_price,
							null hub_price,
							null fwdmonth,
							null adjustment,
							null priced_by_broker,
							null seasonality,
							0 IsPromptAdded
						from Mako.vendor.cme_nymex_futures   
						where	product_symbol in ('RM','HK') and 
								product_description in ('Rbob Gasoline Crack Spread Futures', 'Ny Harbor Ulsd Crack Spread Futures') AND
								settle IS NOT NULL

						UNION ALL

						SELECT 
							trade_date curve_date,
							settle * 42 curve_value,
							strip delivery_period,
							settle * 42 dlvy_price,
							CASE product_symbol
								WHEN 'RB' THEN 'RBOB Bbls' 
								WHEN 'HO' THEN 'ULSD Bbls' 
								ELSE ''
							END mp_product,
							'B' risk_factor,
							'ARM FORWARDS' source_system,
							null parent_ice_basis,
							null basis_price,
							null hub_price,
							null fwdmonth,
							null adjustment,
							null priced_by_broker,
							null seasonality,
							0 IsPromptAdded
						from Mako.vendor.cme_nymex_futures   
						where	((product_symbol in ('RB') and product_description in ('Rbob Gasoline Futures')) OR
								(product_symbol in ('HO') and product_description in ('Ny Harbor Ulsd Futures')))
								AND settle IS NOT NULL					

                    ) src

                    on dst.curve_date = src.curve_date
                    and dst.delivery_period = src.delivery_period
                    and dst.mp_product = src.mp_product
                    and dst.risk_factor = src.risk_factor
                    and dst.source_system = src.source_system

                when matched and exists (
                    select cast(src.curve_value as decimal(9, 4)), cast(src.dlvy_price as decimal(9, 4)),
                           cast(src.parent_ice_basis as varchar(8)), src.fwdmonth,
                           cast(src.priced_by_broker as bit), cast(src.seasonality as varchar(6))
                    except
                    select dst.curve_value, dst.dlvy_price, dst.parent_ice_basis, dst.fwdmonth,
                           dst.priced_by_broker, dst.seasonality
                ) then update set
                    dst.curve_value = src.curve_value,
                    dst.dlvy_price = src.dlvy_price,
                    dst.parent_ice_basis = src.parent_ice_basis,
                    dst.fwdmonth = src.fwdmonth,
                    dst.priced_by_broker = src.priced_by_broker,
                    dst.seasonality = src.seasonality
                    
                when not matched by target then insert (
                    curve_date
                    ,curve_value
                    ,delivery_period
                    ,dlvy_price
                    ,mp_product
                    ,risk_factor
                    ,source_system
                    ,parent_ice_basis
                    ,fwdmonth
                    ,priced_by_broker
                    ,seasonality
					,IsPromptAdded
                    ) values (
                    src.curve_date
                    ,src.curve_value
                    ,src.delivery_period
                    ,src.dlvy_price
                    ,src.mp_product
                    ,src.risk_factor
                    ,src.source_system
                    ,src.parent_ice_basis
                    ,src.fwdmonth
                    ,src.priced_by_broker
                    ,src.seasonality
					,CAST(src.IsPromptAdded AS BIT));

                commit tran;

	-- Chris A. request #2. Rewritten 2026-12-09: reads only the last 7 days of H trade
	-- dates, the only ones the output can contain. Output is unchanged.

    DECLARE @max_trade_date_H DATE,
            @cutoff           DATE;

    SELECT @max_trade_date_H = MAX(trade_date)
        FROM Mako.vendor.ice_raw_settles
        WHERE contract = 'H';

    SET @cutoff = DATEADD(day, -7, @max_trade_date_H);

    WITH contract_list AS (
        SELECT v.contract
            FROM (VALUES ('H'), ('TWB'), ('HEN'), ('TGB'), ('SON')) v (contract)
    ),
    irs AS (
        -- The only rows any output row can depend on.
        SELECT r.trade_date, r.contract, r.strip, r.settlement_price, r.product_id
            FROM Mako.vendor.ice_raw_settles r
            WHERE r.contract IN (
                      SELECT contract
                          FROM contract_list
                  )
              AND r.trade_date >= @cutoff
    ),
    h_min AS (
        SELECT trade_date, MIN(strip) AS min_strip
            FROM irs
            WHERE contract = 'H'
            GROUP BY trade_date
    ),
    first_of_month AS (
        SELECT DISTINCT CONVERT(date, [date]) AS strip
            FROM Mako.calendar.daily_calendar
            WHERE DAY([date]) = 1
    ),
    H_trade_strip AS (
        -- Every month from the prompt H strip out 220 months, per H trade date.
        SELECT c.trade_date,
               b.strip,
               'H' AS contract,
               MONTH(b.strip) AS strip_month
            FROM h_min c
                JOIN first_of_month b ON b.strip >= c.min_strip AND b.strip <= DATEADD(month, 220, c.min_strip)
    ),
    max_basis_strip_dates AS (
        -- Last listed strip per trade date, contract and calendar month.
        SELECT trade_date, contract, MAX(strip) AS max_strip
            FROM irs
            GROUP BY trade_date, contract, MONTH(strip)
    ),
    max_H_strip AS (
        SELECT a.trade_date,
               a.contract,
               MONTH(a.max_strip) AS max_strip_month,
               c.settlement_price AS HH_settlement_price
            FROM max_basis_strip_dates a
                JOIN irs c ON a.trade_date = c.trade_date AND a.max_strip = c.strip AND c.contract = 'H'
            WHERE a.contract = 'H'
    ),
    HH_final AS (
        -- H curve, extended past its last strip with the same month's last listed price.
        SELECT a.trade_date,
               a.strip,
               a.strip_month,
               COALESCE(b.contract, c.contract) AS contract,
               COALESCE(b.settlement_price, c.HH_settlement_price) AS b_settle
            FROM H_trade_strip a
                LEFT JOIN irs b ON b.contract = 'H' AND a.trade_date = b.trade_date AND a.strip = b.strip
                LEFT JOIN max_H_strip c ON a.trade_date = c.trade_date AND c.contract = a.contract AND a.strip_month = c.max_strip_month
    ),
    key_list AS (
        SELECT DISTINCT b.contract, 'H' AS [key], b.product_id, b.trade_date
            FROM irs b
            WHERE b.contract <> 'H'
    ),
    max_basis_strip AS (
        SELECT a.trade_date,
               a.contract,
               MONTH(a.max_strip) AS max_strip_month,
               b.settlement_price AS Basis_settlement_price
            FROM max_basis_strip_dates a
                LEFT JOIN irs b ON a.trade_date = b.trade_date AND a.contract = b.contract AND a.max_strip = b.strip
                JOIN irs c ON a.trade_date = c.trade_date AND a.max_strip = c.strip AND c.contract = 'H'
            WHERE a.contract <> 'H'
    ),
    final AS (
        -- Basis curves on the extended H grid, extended the same way.
        SELECT a.trade_date,
               a.strip,
               d.product_id,
               COALESCE(b.settlement_price, c.Basis_settlement_price) AS b_settle
            FROM HH_final a
                LEFT JOIN key_list d ON a.contract = d.[key] AND a.trade_date = d.trade_date
                LEFT JOIN irs b ON b.trade_date = d.trade_date AND b.contract = d.contract AND b.strip = a.strip
                LEFT JOIN max_basis_strip c ON c.trade_date = d.trade_date AND c.contract = d.contract AND c.max_strip_month = a.strip_month
            WHERE a.contract = 'H'
    ),
    src AS (
        SELECT trade_date AS curve_date,
               b_settle AS curve_value,
               strip AS delivery_period,
               b_settle AS dlvy_price,
               CAST(product_id AS VARCHAR(150)) AS mp_product,
               'B' AS risk_factor,
               'ARM FORWARDS' AS source_system
            FROM final
        UNION ALL
        SELECT trade_date,
               b_settle,
               strip,
               b_settle,
               CAST(53 AS VARCHAR(150)),   -- product_id of contract 'H'
               'F',
               'ARM FORWARDS'
            FROM HH_final
    )
    MERGE INTO paragon.process_product_curves dst
        USING src
            ON dst.curve_date = src.curve_date
               AND dst.delivery_period = src.delivery_period
               AND dst.mp_product = src.mp_product
               AND dst.risk_factor = src.risk_factor
               AND dst.source_system = src.source_system
        WHEN NOT MATCHED BY TARGET THEN
            INSERT (curve_date, curve_value, delivery_period, dlvy_price, mp_product, risk_factor, source_system,
                    parent_ice_basis, fwdmonth, priced_by_broker, seasonality, IsTempFix)
            VALUES (src.curve_date, src.curve_value, src.delivery_period, src.dlvy_price, src.mp_product, src.risk_factor, src.source_system,
                    NULL, NULL, NULL, NULL, 1);

	EXEC vendor.usp_ICE_Loader_Log_End @LogId = @LogId
    end
GO
