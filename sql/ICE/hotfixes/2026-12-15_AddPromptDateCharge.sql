USE [ICE];
GO

-- =============================================================================
-- 2026-12-15_AddPromptDateCharge.sql
-- Target: ARMH-OPSDB01 / ICE, schema arm.
--
-- Adds the objects for the new ICE feed PromptDateCharge:
--   arm.PromptDateCharge               table
--   arm.PromptDateChargeTvp            table type
--   arm.usp_ReplacePromptDateCharge    write proc
--
-- Source: https://www.ice.com/publicdocs/clear_europe/irmParameters/prompt_date_charge.csv
-- This is a public ICE Clear Europe file that needs no login. It is a CURRENT-STATE
-- snapshot with no date of its own (docs/apis/ICE.md 4B). The loader reads it AT
-- MOST ONCE per US Central day and stamps it with ReportDate, that day's date. The
-- proc replaces only the ReportDates in its batch, so the table keeps one copy per
-- day, and loading one day can never touch another day's rows.
--
-- The same objects are in 001/002/003 for a fresh build. This script exists because
-- ICE is already deployed and 001/002 are creation-guarded, and because 003 would
-- re-ALTER all 16 existing procs. This script touches nothing that exists already.
-- Every statement is guarded or CREATE OR ALTER, so it can be re-run.
--
-- DEPLOY ORDER: run this BEFORE the release, and do not skip it. The feed is on
-- in IceSettings' CLASS DEFAULT for EnabledFeeds, and the config binder APPENDS
-- appsettings' list to that default. Deleting "PromptDateCharge" from
-- appsettings.json therefore does NOT turn the feed off. Once the release is live
-- without these objects, every ICE run fails this feed, reports Success = 0 and
-- sends a failure email. The other 21 ICE feeds still load normally.
-- =============================================================================

-- ----------------------------------------------------------------------------
-- arm.PromptDateCharge
--
-- No primary key, on purpose. (ExchCode, LogicalCommodity) repeats: BRN has two
-- rows, one per charge tier, that differ only by Description. The only unique
-- combination seen includes free-text Description, and it was checked on one file
-- only. The write replaces a whole ReportDate, so it needs no key to match on.
-- EffectiveDate is written dd/MM/yyyy in the file. The loader parses it day first.
-- ----------------------------------------------------------------------------
IF (OBJECT_ID('arm.PromptDateCharge', 'U') IS NULL)
    BEGIN
        CREATE TABLE arm.PromptDateCharge
        (
            ReportDate             DATE          NOT NULL,
            EffectiveDate          DATE          NOT NULL,
            ExchCode               VARCHAR(10)   NOT NULL,
            LogicalCommodity       VARCHAR(20)   NOT NULL,
            OutrightCharge         DECIMAL(18,6) NULL,
            PreviousOutrightCharge DECIMAL(18,6) NULL,
            SpreadCharge           DECIMAL(18,6) NULL,
            PreviousSpreadCharge   DECIMAL(18,6) NULL,
            LongOrShort            VARCHAR(50)   NULL,
            Description            VARCHAR(500)  NULL,
            MarginUnits            VARCHAR(20)   NULL,
            Currency               VARCHAR(10)   NULL,
            AssetClass             VARCHAR(50)   NULL,
            Sector                 VARCHAR(50)   NULL,
            SourcePath             VARCHAR(500)  NULL,
            ModifiedAtUtc          DATETIME2(3)  NOT NULL CONSTRAINT DF_ICE_PromptDateCharge_ModifiedAtUtc DEFAULT (SYSUTCDATETIME())
        );
    END
GO

IF (NOT EXISTS
    (
        SELECT 1
            FROM sys.indexes
            WHERE [name] = 'CIX_PromptDateCharge_ReportDate'
                AND object_id = OBJECT_ID('arm.PromptDateCharge')
    ))
    BEGIN
        CREATE CLUSTERED INDEX CIX_PromptDateCharge_ReportDate
            ON arm.PromptDateCharge (ReportDate, ExchCode, LogicalCommodity);
    END
GO

-- ----------------------------------------------------------------------------
-- arm.PromptDateChargeTvp -> arm.PromptDateCharge   (feed: PromptDateCharge)
-- Column NAME + ORDER + TYPE must match IceDescriptors.PromptDateChargeTable;
-- IceTvpContractTests asserts it against 002, which holds the same definition.
-- ----------------------------------------------------------------------------
IF (TYPE_ID('arm.PromptDateChargeTvp') IS NULL)
    BEGIN
        CREATE TYPE arm.PromptDateChargeTvp AS TABLE
        (
            ReportDate             DATE          NOT NULL,
            EffectiveDate          DATE          NOT NULL,
            ExchCode               VARCHAR(10)   NOT NULL,
            LogicalCommodity       VARCHAR(20)   NOT NULL,
            OutrightCharge         DECIMAL(18,6) NULL,
            PreviousOutrightCharge DECIMAL(18,6) NULL,
            SpreadCharge           DECIMAL(18,6) NULL,
            PreviousSpreadCharge   DECIMAL(18,6) NULL,
            LongOrShort            VARCHAR(50)   NULL,
            Description            VARCHAR(500)  NULL,
            MarginUnits            VARCHAR(20)   NULL,
            Currency               VARCHAR(10)   NULL,
            AssetClass             VARCHAR(50)   NULL,
            Sector                 VARCHAR(50)   NULL,
            SourcePath             VARCHAR(500)  NULL
        );
    END
GO

-- ----------------------------------------------------------------------------
-- arm.usp_ReplacePromptDateCharge -> arm.PromptDateCharge
--
-- REPLACES every ReportDate present in @Records: one DELETE and one INSERT in a
-- single transaction, so a reader never sees a half-written day. This is safe
-- only because the loader writes the whole file in ONE call; a second call for the
-- same day would delete the first call's rows. The reader also refuses an empty or
-- partly unparseable file, so a bad download cannot replace a good day with less.
-- ----------------------------------------------------------------------------
CREATE OR ALTER PROCEDURE arm.usp_ReplacePromptDateCharge
    @Records arm.PromptDateChargeTvp READONLY
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @Inserted INT;

    BEGIN TRANSACTION;

    DELETE tgt
        FROM arm.PromptDateCharge AS tgt
        WHERE tgt.ReportDate IN
            (
                SELECT DISTINCT r.ReportDate
                    FROM @Records AS r
            );

    INSERT INTO arm.PromptDateCharge
        (ReportDate, EffectiveDate, ExchCode, LogicalCommodity, OutrightCharge, PreviousOutrightCharge,
         SpreadCharge, PreviousSpreadCharge, LongOrShort, Description, MarginUnits, Currency,
         AssetClass, Sector, SourcePath, ModifiedAtUtc)
    SELECT r.ReportDate, r.EffectiveDate, r.ExchCode, r.LogicalCommodity, r.OutrightCharge, r.PreviousOutrightCharge,
        r.SpreadCharge, r.PreviousSpreadCharge, r.LongOrShort, r.Description, r.MarginUnits, r.Currency,
        r.AssetClass, r.Sector, r.SourcePath, SYSUTCDATETIME()
        FROM @Records AS r;

    SET @Inserted = @@ROWCOUNT;

    COMMIT TRANSACTION;

    SELECT @Inserted AS RecordsProcessed;
END
GO
