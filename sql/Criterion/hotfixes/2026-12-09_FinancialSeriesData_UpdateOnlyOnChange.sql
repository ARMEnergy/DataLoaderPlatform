-- =============================================================================
-- 2026-12-09_FinancialSeriesData_UpdateOnlyOnChange.sql
-- Target: ARMH-OPSDB01 / Criterion.  Replaces arm.usp_BulkMergeFinancialSeriesData.
-- Body = sql/Criterion/003 (same change applied there). Production's definition
-- was verified byte-identical to the pre-change 003 on 2026-12-09.
--
-- WHY. Criterion ships DaysBack=30 / SettledAfterDays=30, so every day in the
-- window is hot. Its hot key is the UTC run date, so the 18:00 Central run
-- (00:00 UTC) re-reads all ~478 units. Each source row of
-- data_series.financial_json_latest carries a series' WHOLE history (~2,400
-- points), so that run sends ~168M rows. The old MERGE updated every
-- matched row unconditionally:
--     RunId 6661, 2026-12-08 18:00 Central: TotalRecords 168,174,227;
--     166,817,482 rows of arm.Financial_SeriesData re-stamped in one UTC hour.
-- That is ~168M physical writes a day (log, IX_..._ModifiedAtUtc churn), and it
-- leaves ModifiedAtUtc unable to mean "changed". That is the BLOCKER recorded in
-- hotfixes/2026-12-01_MakoMergeCriterionFinancial_SkipOrphansAndBatch.sql:
-- Mako.DLP.merge_criterion_financial (step 12) selects on ModifiedAtUtc and
-- cannot re-merge 155M+ rows a day.
--
-- WHAT CHANGES.
--   WHEN MATCHED  ->  WHEN MATCHED AND EXISTS (SELECT s.[Value] EXCEPT SELECT tgt.[Value])
--   The EXCEPT form is NULL-safe ([Value] is a nullable FLOAT): NULL->x, x->NULL
--   and x->y update; NULL->NULL and x->x do not. Values come from the same JSON
--   text through the same parser each run, so an unchanged value is bit-identical.
--
-- SIDE EFFECTS (deliberate):
--   * RecordsProcessed (core.LoadLog) and core.LoaderRun_Summary.TotalRecords for
--     Criterion drop from ~168M/day to inserted + changed rows. A reload of an
--     unchanged window reporting ~0 is CORRECT. If Platform:Watchdog DATA_VOLUME is
--     enabled, Criterion needs Volume:BaselineFromCentral set to the deploy date
--     (same as ICE 2026-11-11 and AGSI 2026-11-17), or it reads as a permanent drop.
--   * arm.usp_ValidateLoad's OrphanSeriesData check scans rows with ModifiedAtUtc
--     in the last 48h. New publications arrive as NEW FinancialJsonIds (inserts,
--     still stamped), so new orphans are still caught. An existing orphan whose
--     values do not change stops being re-reported once it is 48h old.
--     arm.usp_ValidateIntegrity still sees every orphan.
--   * Mako step 12 then picks up only real changes, so its catch-up becomes
--     feasible.
--   * Signature, TVP, intraday collapse and the de-dup ordering are unchanged.
--     No C# change and no release is needed.
--
-- 🔒 PRODUCTION WRITE (DDL). Run by the owner, not by Claude. Idempotent.
-- Not during a Criterion run: the change takes effect on the next MERGE call,
-- and a mid-run switch is harmless but makes that run's TotalRecords a mixture.
--
-- Verify afterwards (read-only):
--   SELECT LoaderRunId, StartTime, UnitsTotal, TotalRecords
--   FROM DataLoaderPlatform.core.LoaderRun_Summary
--   WHERE LoaderName = 'Criterion' ORDER BY StartTime DESC;
-- The next 18:00 Central run should report far below 168M. What remains is new
-- publications (inserts) plus any in-place value edits. See the API-doc note on
-- whether a FinancialJsonId's data is immutable.
-- =============================================================================

USE Criterion;
GO

SET ANSI_NULLS ON;
GO
SET QUOTED_IDENTIFIER ON;
GO

CREATE OR ALTER PROCEDURE arm.usp_BulkMergeFinancialSeriesData
    @Records arm.FinancialSeriesDataTvp READONLY
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    ;WITH src AS
    (
        SELECT *, ROW_NUMBER() OVER (
                    PARTITION BY FinancialJsonId, [Date]
                    ORDER BY [Value] DESC) AS rn
        FROM @Records
    )
    MERGE arm.Financial_SeriesData AS tgt
    USING (SELECT * FROM src WHERE rn = 1) AS s
       ON  tgt.FinancialJsonId = s.FinancialJsonId
       AND tgt.[Date]          = s.[Date]
    WHEN MATCHED AND EXISTS (SELECT s.[Value] EXCEPT SELECT tgt.[Value]) THEN UPDATE SET
        [Value]       = s.[Value],
        ModifiedAtUtc = SYSUTCDATETIME()
    WHEN NOT MATCHED BY TARGET THEN
        INSERT (FinancialJsonId, [Date], [Value], ModifiedAtUtc)
        VALUES (s.FinancialJsonId, s.[Date], s.[Value], SYSUTCDATETIME());

    SELECT @@ROWCOUNT AS RecordsProcessed;
END
GO
