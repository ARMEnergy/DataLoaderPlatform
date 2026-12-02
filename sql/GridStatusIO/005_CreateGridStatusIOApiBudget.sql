-- =====================================================================================
-- GridStatusIO 005 - daily API request budget (hand-written; NOT produced by the generator)
--
-- Design: docs\design\GridStatusIO.md §4.1a. Run after 001-003 and BEFORE the release that
-- carries the budget handler: the loader FAILS CLOSED (makes no request at all) when it
-- cannot reserve a request here.
-- =====================================================================================
/*
    arm.ApiRequestBudget - one row per Central day: how many GridStatus API requests this
    loader has made (every page and every retry), and how many it refused at the cap.

    arm.usp_ReserveApiRequest @BudgetDay, @DailyLimit, @Granted OUT, @Used OUT
      Atomically reserves ONE request for @BudgetDay if fewer than @DailyLimit have been made.
      Called by the loader immediately before each HTTP send, so the count is exact across
      processes and machines (a dev-machine run and the scheduled run share it).

    Idempotent: creation-guarded; re-running changes nothing that exists.
    Not dropped by 999 (generated); drop by hand if this table is ever retired.
*/

USE [GridStatusIO];
GO

IF OBJECT_ID(N'[arm].[ApiRequestBudget]', N'U') IS NULL
BEGIN
    CREATE TABLE [arm].[ApiRequestBudget]
    (
        [BudgetDay]        DATE         NOT NULL,
        [Requests]         INT          NOT NULL CONSTRAINT [DF_ApiRequestBudget_Requests] DEFAULT (0),
        [Refused]          INT          NOT NULL CONSTRAINT [DF_ApiRequestBudget_Refused] DEFAULT (0),
        [LastRequestAtUtc] DATETIME2(3) NULL,
        CONSTRAINT [PK_ApiRequestBudget] PRIMARY KEY CLUSTERED ([BudgetDay])
    );
END
GO

IF OBJECT_ID(N'[arm].[usp_ReserveApiRequest]', N'P') IS NULL
    EXEC (N'CREATE PROCEDURE [arm].[usp_ReserveApiRequest] AS BEGIN SET NOCOUNT ON; END');
GO
ALTER PROCEDURE [arm].[usp_ReserveApiRequest]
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
    IF NOT EXISTS (SELECT 1 FROM [arm].[ApiRequestBudget] WITH (UPDLOCK, HOLDLOCK) WHERE [BudgetDay] = @BudgetDay)
        INSERT [arm].[ApiRequestBudget] ([BudgetDay]) VALUES (@BudgetDay);

    UPDATE [arm].[ApiRequestBudget]
       SET [Requests] = [Requests] + 1,
           [LastRequestAtUtc] = SYSUTCDATETIME()
     WHERE [BudgetDay] = @BudgetDay
       AND [Requests] < @DailyLimit;

    SET @Granted = CASE WHEN @@ROWCOUNT = 1 THEN 1 ELSE 0 END;

    IF @Granted = 0
        UPDATE [arm].[ApiRequestBudget] SET [Refused] = [Refused] + 1 WHERE [BudgetDay] = @BudgetDay;

    SELECT @Used = [Requests] FROM [arm].[ApiRequestBudget] WHERE [BudgetDay] = @BudgetDay;

    COMMIT TRANSACTION;
END
GO
