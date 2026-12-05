-- =====================================================================================
-- EOX hotfix 2026-12-03 - Financial_WTI 1st Line back under location code A1
--
-- WHY
--   EOX publishes "Financial_WTI 1st Line" as location code EP. Every consumer has always
--   seen it as A1 (the incumbent dbo.CrudeOil holds 188k A1 rows and no EP). Until now the
--   rename was post-run step 19, EOX.arm.wti_1st_line_code, which runs
--       UPDATE arm.CrudeOil SET LocationCode = 'A1', Code = CONCAT(YEAR, MONTH, DAY, '_A1_', TimeKey)
--       WHERE location = 'Financial_WTI 1st Line'
--   LocationCode is in the PK and the loader re-reads 30 days every run, so each run put
--   the EP key back beside the renamed A1 one. Step 19 then hit a PK violation on
--   (2026-08-31, A1, C01) and rolled back, on every run from ~2026-10-01 (logged from
--   2026-11-27, when sql/Core/009 started recording step failures; Watchdog finding
--   ADDPROC_FAILED|EOX|19). Steps 20 and 21 kept succeeding, so:
--     * EOX.arm.CrudeOil: A1 2026-08-05..09-28 (stale), EP 2026-08-31..today, 3,020 twins.
--     * Mako.vendor.eox_raw_oil and its trigger fan-out (eox_oil_monthly / _calendar /
--       _seasonal): NO A1 WTI 1st Line after 2026-09-28, EP from 2026-09-21 instead.
--       armor.v_eox_daily_forwards, fundamentals.eox_forwards etc. read market_code, so
--       WTI 1st Line has been missing for them for two months while every run reported
--       success.
--
--   The release on branch fix/eox-wti-1st-line moves the rename into the loader
--   (EoxLocationRemap), so a row is written as A1 the first time and a re-read updates
--   the same row. It also writes Code ZERO-PADDED (20260105_A1_C01). The legacy unpadded
--   form is ambiguous (2026-01-12 and 2026-11-02 both give 2026112_A1_C01), and code is
--   the PRIMARY KEY of Mako.vendor.eox_raw_oil.
--
-- WHAT THIS DOES (three parts, three databases)
--   Part 1 EOX                - collapses the EP/A1 twins (keeps the NEWER row; ties keep
--                               A1), renames the remaining EP rows to A1, and re-pads Code
--                               on every A1 WTI 1st Line row.
--   Part 2 DataLoaderPlatform - disables step 19 (core.AdditionalProcesses Id 19). Left on,
--                               it would rewrite every Code UNPADDED before the Mako merge.
--                               The proc itself is left in place (re-enable = rollback).
--   Part 3 Mako               - deletes the arm-era EP WTI 1st Line rows (2026-08-01 on)
--                               from eox_raw_oil and the three fan-out tables, then MERGEs
--                               every arm A1 WTI 1st Line row into eox_raw_oil with the
--                               same mapping as Mako.DLP.merge_eox. Its trigger repopulates
--                               the fan-out. merge_eox itself only re-merges 10 days, so
--                               without this, 2026-09-29..~11-23 would never reach Mako.
--                               The 2021-2022 EP rows (pre-DLP, legacy) are NOT touched.
--
--   Each part is one transaction, is idempotent, and re-checks its own precondition. A
--   failed precondition sets NOEXEC ON so the rest of the script does not run.
--
-- RUN ORDER
--   1. Merge fix/eox-wti-1st-line to master, push, deploy (scripts\Release.ps1).
--   2. Let EOX run ONCE under the new release (runs at :10 past 10/12/14/16/20 Central).
--      Step 19 fails once more on that run, exactly as today. Part 1 checks for this: it
--      refuses unless an A1 row dated 2026-12-01 or later exists, which only the new
--      loader writes. Run BEFORE the release, the old loader would re-insert EP
--      rows for 30 days with nothing left to rename them.
--   3. This script, outside an EOX run window.
--
-- PREVIEW (read-only) - run these first if you want the numbers:
--   SELECT LocationCode, COUNT(*) FROM EOX.arm.CrudeOil
--    WHERE Location = 'Financial_WTI 1st Line' GROUP BY LocationCode;
--   SELECT location_code, COUNT(*) FROM Mako.vendor.eox_raw_oil
--    WHERE location = 'Financial_WTI 1st Line' AND curve_date >= '2026-08-01' GROUP BY location_code;
--
-- ROLLBACK
--   Part 2: UPDATE core.AdditionalProcesses SET Enabled = 1 WHERE Id = 19;  (do not, while
--   the new release is live - see Part 2). Parts 1 and 3 are data repairs; the EP rows
--   they remove are recoverable only from the vendor files (re-run EOX with
--   ForceReprocess for the dates).
-- =====================================================================================

USE EOX;
GO

-- ===================================================================== Part 1 - EOX
SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @Loc VARCHAR(128) = 'Financial_WTI 1st Line';

-- Step 19 last succeeded 2026-09-28, so before the release NO A1 row is dated later than
-- that; an A1 row from 2026-12-01 on can only have been written by the new loader.
IF NOT EXISTS (
    SELECT 1 FROM arm.CrudeOil
    WHERE Location = @Loc AND LocationCode = 'A1' AND CurveDate >= '2026-12-01')
BEGIN
    RAISERROR('Part 1 refused: no A1 row dated 2026-12-01 or later, so the fixed loader has not run yet. Deploy the release, let EOX run once, then re-run this script. Nothing was changed.', 16, 1);
    SET NOEXEC ON;
END;
GO

SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @Loc VARCHAR(128) = 'Financial_WTI 1st Line';
DECLARE @Twins INT, @Renamed INT, @Repadded INT;

BEGIN TRANSACTION;

    -- a. EP/A1 twins on one (CurveDate, TimeKey): keep the newer, ties keep A1. The two
    --    branches are mutually exclusive for a pair, so exactly one row of each goes.
    DELETE x
    FROM arm.CrudeOil AS x
    JOIN arm.CrudeOil AS y
      ON  y.CurveDate = x.CurveDate
      AND y.TimeKey   = x.TimeKey
      AND y.Location  = @Loc
    WHERE x.Location = @Loc
      AND (   (x.LocationCode = 'EP' AND y.LocationCode = 'A1'
               AND ISNULL(y.ModifiedAtUtc, '19000101') >= ISNULL(x.ModifiedAtUtc, '19000101'))
           OR (x.LocationCode = 'A1' AND y.LocationCode = 'EP'
               AND ISNULL(y.ModifiedAtUtc, '19000101') >  ISNULL(x.ModifiedAtUtc, '19000101')));
    SET @Twins = @@ROWCOUNT;

    -- b. What is left under EP has no A1 twin: rename it.
    UPDATE arm.CrudeOil
       SET LocationCode  = 'A1',
           Code          = CONVERT(CHAR(8), CurveDate, 112) + '_A1_' + TimeKey,
           ModifiedAtUtc = SYSUTCDATETIME()
     WHERE Location = @Loc AND LocationCode = 'EP';
    SET @Renamed = @@ROWCOUNT;

    -- c. The rows step 19 renamed carry the unpadded legacy Code: pad them.
    UPDATE arm.CrudeOil
       SET Code = CONVERT(CHAR(8), CurveDate, 112) + '_A1_' + TimeKey
     WHERE Location = @Loc AND LocationCode = 'A1'
       AND (Code IS NULL OR Code <> CONVERT(CHAR(8), CurveDate, 112) + '_A1_' + TimeKey);
    SET @Repadded = @@ROWCOUNT;

    IF EXISTS (SELECT 1 FROM arm.CrudeOil WHERE Location = @Loc AND LocationCode <> 'A1')
        THROW 50001, 'Part 1: WTI 1st Line rows under a code other than A1 remain; rolled back.', 1;

COMMIT TRANSACTION;

PRINT CONCAT('Part 1 EOX: twins removed ', @Twins, ', EP renamed ', @Renamed, ', codes padded ', @Repadded, '.');
GO

-- If Part 1's work batch failed at run time (rolled back), SSMS still moves on to the next
-- batch. Stop here so step 19 is not disabled over un-repaired data.
IF EXISTS (SELECT 1 FROM arm.CrudeOil WHERE Location = 'Financial_WTI 1st Line' AND LocationCode <> 'A1')
BEGIN
    RAISERROR('Part 1 did not complete (non-A1 WTI 1st Line rows remain). Stopping before Parts 2 and 3.', 16, 1);
    SET NOEXEC ON;
END;
GO

USE DataLoaderPlatform;
GO

-- ===================================================================== Part 2 - step 19 off
SET NOCOUNT ON;
SET XACT_ABORT ON;

UPDATE core.AdditionalProcesses
   SET Enabled = 0
 WHERE Id = 19
   AND ProcessText = 'EOX.arm.wti_1st_line_code'
   AND Enabled = 1;

PRINT CONCAT('Part 2 DataLoaderPlatform: step 19 disabled (rows changed: ', @@ROWCOUNT, ').');

IF EXISTS (SELECT 1 FROM core.AdditionalProcesses
           WHERE ProcessText = 'EOX.arm.wti_1st_line_code' AND Enabled = 1)
BEGIN
    RAISERROR('Part 2: EOX.arm.wti_1st_line_code is still enabled (under an Id other than 19?). Stopping before Mako.', 16, 1);
    SET NOEXEC ON;
END;
GO

USE Mako;
GO

-- ===================================================================== Part 3 - Mako
SET NOCOUNT ON;
SET XACT_ABORT ON;

IF EXISTS (SELECT 1 FROM EOX.arm.CrudeOil
           WHERE Location = 'Financial_WTI 1st Line' AND LocationCode <> 'A1')
BEGIN
    RAISERROR('Part 3 refused: EOX.arm.CrudeOil still holds non-A1 WTI 1st Line rows; Part 1 has not completed. Nothing was changed.', 16, 1);
    SET NOEXEC ON;
END;
GO

SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @Loc  VARCHAR(128) = 'Financial_WTI 1st Line';
DECLARE @From DATE         = '2026-08-01';   -- arm era; the 2021-2022 EP rows are legacy and stay
DECLARE @now  DATETIME     = CURRENT_TIMESTAMP;
DECLARE @Codes TABLE (code VARCHAR(128) PRIMARY KEY);
DECLARE @Fan INT = 0, @Raw INT, @Merged INT;

BEGIN TRANSACTION;

    INSERT INTO @Codes (code)
    SELECT code FROM vendor.eox_raw_oil
    WHERE location = @Loc AND location_code = 'EP' AND curve_date >= @From;

    -- Fan-out first: its rows are keyed by eox_data_code = eox_raw_oil.code (every one of
    -- these codes embeds _EP_, so the code alone identifies them).
    DELETE t FROM vendor.eox_oil_monthly  AS t JOIN @Codes AS c ON c.code = t.eox_data_code;
    SET @Fan += @@ROWCOUNT;
    DELETE t FROM vendor.eox_oil_calendar AS t JOIN @Codes AS c ON c.code = t.eox_data_code;
    SET @Fan += @@ROWCOUNT;
    DELETE t FROM vendor.eox_oil_seasonal AS t JOIN @Codes AS c ON c.code = t.eox_data_code;
    SET @Fan += @@ROWCOUNT;

    DELETE t FROM vendor.eox_raw_oil AS t JOIN @Codes AS c ON c.code = t.code;
    SET @Raw = @@ROWCOUNT;

    -- Same match, mapping and insert filter as Mako.DLP.merge_eox's eox_raw_oil block,
    -- over every arm WTI 1st Line row instead of the last 10 days. Matched rows keep their
    -- existing code (merge_eox never updates code); the trigger fans out both actions.
    MERGE INTO vendor.eox_raw_oil AS t
    USING (SELECT CurveDate, LocationCode, TimeKey, Code, ContractTerm, ContractName,
                  ContractBegin, ContractEnd, Location, Mid, Bid, Ask, FileName
           FROM EOX.arm.CrudeOil
           WHERE Location = @Loc AND LocationCode = 'A1' AND CurveDate >= @From) AS s
       ON  s.CurveDate    = t.curve_date
       AND s.LocationCode = t.location_code
       AND s.TimeKey      = t.time_key
    WHEN MATCHED THEN UPDATE SET
          t.contract_term    = s.ContractTerm
         ,t.contract_name    = s.ContractName
         ,t.contract_begin   = s.ContractBegin
         ,t.contract_end     = s.ContractEnd
         ,t.location         = s.Location
         ,t.mid              = s.Mid
         ,t.bid              = s.Bid
         ,t.ask              = s.Ask
         ,t.filename         = s.FileName
         ,t.update_timestamp = @now
         ,t.IsDLP            = 1
    WHEN NOT MATCHED BY TARGET AND s.Code IS NOT NULL AND s.Code <> '#N/A' THEN
        INSERT (code, curve_date, location_code, contract_term, contract_name, contract_begin,
                contract_end, time_key, location, mid, bid, ask, filename, IsDLP)
        VALUES (s.Code, s.CurveDate, s.LocationCode, s.ContractTerm, s.ContractName, s.ContractBegin,
                s.ContractEnd, s.TimeKey, s.Location, s.Mid, s.Bid, s.Ask, s.FileName, 1);
    SET @Merged = @@ROWCOUNT;

    IF EXISTS (SELECT 1 FROM vendor.eox_raw_oil
               WHERE location = @Loc AND location_code = 'EP' AND curve_date >= @From)
        THROW 50002, 'Part 3: arm-era EP rows remain in vendor.eox_raw_oil; rolled back.', 1;

    IF EXISTS (SELECT 1 FROM vendor.eox_oil_monthly  AS t JOIN @Codes AS c ON c.code = t.eox_data_code)
    OR EXISTS (SELECT 1 FROM vendor.eox_oil_calendar AS t JOIN @Codes AS c ON c.code = t.eox_data_code)
    OR EXISTS (SELECT 1 FROM vendor.eox_oil_seasonal AS t JOIN @Codes AS c ON c.code = t.eox_data_code)
        THROW 50003, 'Part 3: fan-out rows for the deleted EP codes remain; rolled back.', 1;

COMMIT TRANSACTION;

PRINT CONCAT('Part 3 Mako: fan-out EP rows deleted ', @Fan, ', raw EP rows deleted ', @Raw, ', A1 rows merged ', @Merged, '.');
GO

SET NOEXEC OFF;
GO
