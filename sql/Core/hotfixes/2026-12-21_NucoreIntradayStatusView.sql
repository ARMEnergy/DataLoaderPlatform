USE [DataLoaderPlatform];
GO

-- =============================================================================
-- 2026-12-21_NucoreIntradayStatusView.sql
-- core.vw_NucoreIntradayStatus: what the NUCORE intraday loader last found and loaded, for the
-- Power P&L Dashboard (docs/design/NUCORE.md §8.6). Read-only; reads core.LoadLog only.
--
-- One row per (Endpoint, Date) that any intraday run read while the CURRENT System Date S was
-- current. It is the union over those runs, so a run that stopped early (the daily run started)
-- cannot shrink the list, and P keeps its row after the post-roll grace ends.
--   Endpoint, Date          the unit, e.g. PositionSummary 2026-12-21
--   Role                    'S' (the current System Date), 'P' (the one before it) or 'Window'
--                           (another date in RtHourlyPositions'/TradeBlotterView's window)
--   SystemDate              S, as the loader detected it
--   PriorSystemDate         P: the latest System Date below S stored in NUCORE.dbo.PositionSummary
--   SystemDateDetectedAt    when the latest run detected S
--   SystemDateFirstSeenAt   when an intraday run first detected S (the start of the post-roll grace)
--   InGrace                 1 while the latest run also re-read P
--   LastLoadedAt            the newest SUCCESSFUL load of (Endpoint, Date), by either loader
--   LastLoadedBy            NUCORE (daily) or NUCORE_Intraday
--   LastAttemptAt           the newest finished attempt of any outcome, by either loader
--   LastAttemptSucceeded    0 when that attempt failed (e.g. "doubled read") or did not complete
--                           because the daily run started; the previous good copy is still stored
--   LastAttemptError        its error text, first 400 characters
--   ReadAfterRoll           P rows only: 1 when P has a successful load that STARTED after S was
--                           first seen, i.e. after NuCore's Date-Roll closed P
-- Times are US Central datetimeoffset(0) (the convention for new objects); core.LoadLog keeps UTC.
--
-- ⚠ It parses the load-log keys and displays NucoreIntradayWindow writes
--   (src/DataLoader.NUCORE/NucoreIntradayWindow.cs):
--     probe   key 'SystemDate;s=<yyyy-MM-dd>;p=<yyyy-MM-dd|none>;grace=<0|1>;run=<32 hex>', display 'SystemDate'
--     unit    key '<Endpoint>;date=<yyyy-MM-dd>;run=<32 hex>', display '<Endpoint> <yyyy-MM-dd>'
--   The daily loader's keys start '<Endpoint>;date=<yyyy-MM-dd>' too, which is how its loads count.
--   Change those formats and this view together.
-- COST           S comes from an index-only TOP (1) on IX_LoadLog_LoaderId_WorkUnitKey (LoaderId,
--                WorkUnitKey) INCLUDE (IsComplete, CompletedAtUtc): System Dates only move forward
--                and the key sorts by date. Then S's own probe rows (at most ~144 a day while S is
--                current), their runs' units through IX_LoadLog_RunId, and per (Endpoint, Date) a
--                seek on each loader's key prefix.
-- READERS        Need a user in DataLoaderPlatform and SELECT on this view only. Ownership
--                chaining (core is owned by dbo) covers core.LoadLog. See the commented GRANT
--                at the end.
-- WHERE IT RUNS  ARMH-OPSDB01 / DataLoaderPlatform. 🔒 PROD write: owner only. Re-runnable
--                (CREATE OR ALTER). Independent of the release and of the schedule.
-- =============================================================================

CREATE OR ALTER VIEW core.vw_NucoreIntradayStatus
AS
WITH Latest AS (
    SELECT TOP (1) SUBSTRING(l.WorkUnitKey, 14, 10) AS SText
        FROM core.LoadLog AS l
        WHERE l.LoaderId = N'NUCORE_Intraday'
          AND l.WorkUnitKey LIKE N'SystemDate;s=%'
          AND l.IsComplete = 1
        ORDER BY l.WorkUnitKey DESC
),
SProbes AS (
    SELECT p.LoadLogId, p.RunId, p.WorkUnitKey, p.CompletedAtUtc
        FROM Latest AS x
            JOIN core.LoadLog AS p
                ON p.LoaderId = N'NUCORE_Intraday'
               AND p.WorkUnitKey LIKE N'SystemDate;s=' + x.SText + N';%'
               AND p.IsComplete = 1
),
Detected AS (
    SELECT TOP (1)
           CONVERT(DATE, SUBSTRING(sp.WorkUnitKey, 14, 10), 23) AS SystemDate,
           TRY_CONVERT(DATE, SUBSTRING(sp.WorkUnitKey, 27, 10), 23) AS PriorSystemDate,
           CONVERT(BIT, CASE WHEN CHARINDEX(N';grace=1;', sp.WorkUnitKey) > 0 THEN 1 ELSE 0 END) AS InGrace,
           sp.CompletedAtUtc AS DetectedAtUtc,
           fs.FirstSeenAtUtc
        FROM SProbes AS sp
            CROSS JOIN (
                SELECT MIN(f.CompletedAtUtc) AS FirstSeenAtUtc
                    FROM SProbes AS f
            ) AS fs
        ORDER BY sp.LoadLogId DESC
),
Units AS (
    SELECT DISTINCT
           LEFT(u.WorkUnitDisplay, NULLIF(CHARINDEX(N' ', u.WorkUnitDisplay), 0) - 1) AS Endpoint,
           RIGHT(u.WorkUnitDisplay, 10) AS DateText,
           TRY_CONVERT(DATE, RIGHT(u.WorkUnitDisplay, 10), 23) AS [Date]
        FROM SProbes AS sp
            JOIN core.LoadLog AS u
                ON u.RunId = sp.RunId
        WHERE u.LoaderId = N'NUCORE_Intraday'
          AND u.WorkUnitDisplay <> N'SystemDate'
          AND CHARINDEX(N' ', u.WorkUnitDisplay) > 1
          -- Only '<Endpoint> <yyyy-MM-dd>' displays.
          AND TRY_CONVERT(DATE, RIGHT(u.WorkUnitDisplay, 10), 23) IS NOT NULL
)
SELECT un.Endpoint,
       un.[Date],
       CASE
           WHEN un.[Date] = d.SystemDate THEN 'S'
           WHEN un.[Date] = d.PriorSystemDate THEN 'P'
           ELSE 'Window'
       END AS Role,
       d.SystemDate,
       d.PriorSystemDate,
       CONVERT(DATETIMEOFFSET(0), d.DetectedAtUtc AT TIME ZONE 'UTC' AT TIME ZONE 'Central Standard Time') AS SystemDateDetectedAt,
       CONVERT(DATETIMEOFFSET(0), d.FirstSeenAtUtc AT TIME ZONE 'UTC' AT TIME ZONE 'Central Standard Time') AS SystemDateFirstSeenAt,
       d.InGrace,
       CONVERT(DATETIMEOFFSET(0), ok.CompletedAtUtc AT TIME ZONE 'UTC' AT TIME ZONE 'Central Standard Time') AS LastLoadedAt,
       ok.LoaderId AS LastLoadedBy,
       CONVERT(DATETIMEOFFSET(0), la.StartedAtUtc AT TIME ZONE 'UTC' AT TIME ZONE 'Central Standard Time') AS LastAttemptAt,
       CONVERT(BIT, CASE WHEN la.IsComplete = 1 THEN 1 ELSE 0 END) AS LastAttemptSucceeded,
       LEFT(la.ErrorMessage, 400) AS LastAttemptError,
       CASE
           WHEN d.PriorSystemDate IS NULL OR un.[Date] <> d.PriorSystemDate THEN NULL
           WHEN EXISTS (
                    SELECT 1
                        FROM core.LoadLog AS ar
                        WHERE ar.LoaderId IN (N'NUCORE', N'NUCORE_Intraday')
                          AND ar.WorkUnitKey LIKE un.Endpoint + N';date=' + un.DateText + N'%'
                          AND ar.IsComplete = 1
                          AND ar.StartedAtUtc >= d.FirstSeenAtUtc
                ) THEN CONVERT(BIT, 1)
           ELSE CONVERT(BIT, 0)
       END AS ReadAfterRoll
    FROM Units AS un
        CROSS JOIN Detected AS d
        OUTER APPLY (
            SELECT TOP (1) s.CompletedAtUtc, s.LoaderId
                FROM core.LoadLog AS s
                WHERE s.LoaderId IN (N'NUCORE', N'NUCORE_Intraday')
                  AND s.WorkUnitKey LIKE un.Endpoint + N';date=' + un.DateText + N'%'
                  AND s.IsComplete = 1
                ORDER BY s.CompletedAtUtc DESC
        ) AS ok
        OUTER APPLY (
            SELECT TOP (1) a.StartedAtUtc, a.IsComplete, a.ErrorMessage
                FROM core.LoadLog AS a
                WHERE a.LoaderId IN (N'NUCORE', N'NUCORE_Intraday')
                  AND a.WorkUnitKey LIKE un.Endpoint + N';date=' + un.DateText + N'%'
                  AND a.CompletedAtUtc IS NOT NULL
                ORDER BY a.LoadLogId DESC
        ) AS la;
GO

-- =============================================================================
-- READ ACCESS for the dashboard - run SEPARATELY, with the dashboard's real login in place of
-- <DashboardLogin> (it needs no other right in DataLoaderPlatform).
-- =============================================================================
-- USE [DataLoaderPlatform];
-- GO
-- IF (DATABASE_PRINCIPAL_ID(N'<DashboardLogin>') IS NULL)
--     BEGIN
--         CREATE USER [<DashboardLogin>] FOR LOGIN [<DashboardLogin>];
--     END
-- GRANT SELECT ON core.vw_NucoreIntradayStatus TO [<DashboardLogin>];
-- GO
