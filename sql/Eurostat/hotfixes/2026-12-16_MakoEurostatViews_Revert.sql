USE [Mako];
GO

-- =====================================================================================
-- Eurostat H4 REVERT - restores ESTAT.v_nrg_cb_gasm, v_nrg_cb_pem, v_nrg_chdd_m, v_nrg_ti_gasm
-- and v_nrg_te_gasm to their production definitions as captured read-only on 2026-12-16
-- (scratchpad\eurostat-baseline\ESTAT.v_*.sql, from sys.sql_modules).
--
-- WHERE IT RUNS    ARMH-OPSDB01 / Mako. 🔒 PROD write: owner only.
-- WHEN             Only to undo H4. ⚠ Without H4's WHERE Value IS NOT NULL, the views also
--                  return the status-only rows Mako.DLP.merge_eurostat writes (Value NULL, E2).
--                  Nothing else differs; the views neither break nor change shape.
-- WHAT IT CHANGES  CREATE OR ALTER of the five views (permissions are kept). The bodies below
--                  are verbatim from the capture, original layout, including the comment lines
--                  stored ahead of CREATE; only "CREATE" became "CREATE OR ALTER".
-- RE-RUNNABLE      Yes. No guard is needed: these definitions work on the old and new tables.
-- =====================================================================================
GO

CREATE OR ALTER VIEW ESTAT.v_nrg_cb_gasm
AS
SELECT Id,
       EnergyBalance,
       SIEC,
       UnitOfMeasure,
       GeopiliticalEntity,
       TimeYear,
       TimeMonth,
       Value
	FROM ESTAT.nrg_cb_gasm
GO
--ESTAT.v_nrg_cb_gasm
--ESTAT.v_nrg_cb_pem

CREATE OR ALTER VIEW ESTAT.v_nrg_cb_pem
AS
SELECT Id,
       TimeFrequency,
       SIEC,
       UnitOfMeasure,
       GeopiliticalEntity,
       TimeYear,
       TimeMonth,
       Value
	FROM ESTAT.nrg_cb_pem
GO
--ESTAT.v_nrg_cb_gasm
--ESTAT.v_nrg_cb_pem
--ESTAT.v_nrg_chdd_m

CREATE OR ALTER VIEW ESTAT.v_nrg_chdd_m
AS
SELECT Id,
       TimeFrequency,
       UnitOfMeasure,
       EnergyIndicator,
       GeopiliticalEntity,
       TimeYear,
       TimeMonth,
       Value
	FROM ESTAT.nrg_chdd_m
GO

CREATE OR ALTER VIEW ESTAT.v_nrg_te_gasm
AS
SELECT Id,
       TimeFrequency,
       SIEC,
       Partner,
       UnitOfMeasure,
       GeopiliticalEntity,
       TimeYear,
       TimeMonth,
       Value
	FROM ESTAT.nrg_te_gasm

GO
--ESTAT.v_nrg_cb_gasm
--ESTAT.v_nrg_cb_pem
--ESTAT.v_nrg_chdd_m
--ESTAT.v_nrg_ti_gasm

CREATE OR ALTER VIEW ESTAT.v_nrg_ti_gasm
AS
SELECT Id,
       TimeFrequency,
       SIEC,
       Partner,
       UnitOfMeasure,
       GeopiliticalEntity,
       TimeYear,
       TimeMonth,
       Value
	FROM ESTAT.nrg_ti_gasm
GO
