USE DataLoaderPlatform;
GO
-- Read-only. Run daily for the first week after the cutover (docs/runbooks/loader-dispatcher.md).
-- All times Central. LoaderRun_Summary.StartTime is a Central datetime without offset.
SET NOCOUNT ON;
DECLARE @Now   DATETIMEOFFSET(0) = SYSDATETIMEOFFSET() AT TIME ZONE 'Central Standard Time';
DECLARE @Since DATETIMEOFFSET(0) = DATEADD(HOUR, -24, @Now);

-- 1. Requests per loader in the last 24 h. Healthy: every source-2 loader that has a slot in the
--    last 24 h shows Started rows; Skipped rows have a reason in set 3.
SELECT li.Name AS LoaderName, s.ScheduleSourceId, t.Code AS RequestType, st.Code AS Status, COUNT(*) AS Requests,
       MAX(r.StartedAt) AS LastAt
  FROM core.LoaderRunRequest AS r
  JOIN core.LoaderInfo AS li ON li.Id = r.LoaderId
  JOIN core.LoaderSchedule AS s ON s.LoaderId = r.LoaderId
  JOIN core.RunRequestType AS t ON t.RunRequestTypeId = r.RunRequestTypeId
  JOIN core.RunRequestStatus AS st ON st.RunRequestStatusId = r.RunRequestStatusId
 WHERE r.RequestedAt >= @Since
 GROUP BY li.Name, s.ScheduleSourceId, t.Code, st.Code
 ORDER BY li.Name, t.Code, st.Code;

-- 2. Source-2 loaders with NO request at all in the last 24 h. Healthy: only loaders whose cron
--    has no slot in the window (e.g. weekday-only loaders on a Sunday). Compare with set 5.
SELECT li.Name AS LoaderName, s.IsEnabled
  FROM core.LoaderSchedule AS s
  JOIN core.LoaderInfo AS li ON li.Id = s.LoaderId
 WHERE s.ScheduleSourceId = 2
   AND NOT EXISTS (SELECT 1 FROM core.LoaderRunRequest AS r WHERE r.LoaderId = s.LoaderId AND r.RequestedAt >= @Since)
 ORDER BY li.Name;

-- 3. Everything not Started cleanly: Skipped, Failed, killed, launch not recorded. Healthy: Skipped
--    "already running" / "superseded" / "covered by request" only.
SELECT r.RequestId, li.Name AS LoaderName, t.Code AS RequestType, st.Code AS Status, r.DueAt, r.StartedAt,
       r.KilledAt, r.LaunchRecordedAt, r.Detail
  FROM core.LoaderRunRequest AS r
  JOIN core.LoaderInfo AS li ON li.Id = r.LoaderId
  JOIN core.RunRequestType AS t ON t.RunRequestTypeId = r.RunRequestTypeId
  JOIN core.RunRequestStatus AS st ON st.RunRequestStatusId = r.RunRequestStatusId
 WHERE r.RequestedAt >= @Since
   AND (r.RunRequestStatusId IN (3, 4) OR r.KilledAt IS NOT NULL
        OR (r.RunRequestStatusId = 2 AND r.LaunchRecordedAt IS NULL))
 ORDER BY r.RequestId;

-- 4. Started requests with no core.LoaderRun_Summary row for that loader starting within 20 minutes.
--    Healthy: empty. (A run that never begins a work unit writes no summary row, so a loader with
--    nothing to do can appear here: check its Log\<Loader>.log before calling it a failure.)
SELECT r.RequestId, li.Name AS LoaderName, r.StartedAt
  FROM core.LoaderRunRequest AS r
  JOIN core.LoaderInfo AS li ON li.Id = r.LoaderId
 WHERE r.RequestedAt >= @Since AND r.RunRequestStatusId = 2 AND r.LaunchRecordedAt IS NOT NULL
   AND r.StartedAt <= DATEADD(MINUTE, -20, @Now)
   AND NOT EXISTS (SELECT 1 FROM core.LoaderRun_Summary AS rs
                    WHERE rs.LoaderName = li.Name
                      AND rs.StartTime >= CAST(r.StartedAt AS DATETIME2(0))
                      AND rs.StartTime <  DATEADD(MINUTE, 20, CAST(r.StartedAt AS DATETIME2(0))))
 ORDER BY r.RequestId;

-- 5. Dispatcher pass gaps over 10 minutes, and passes with errors. Healthy: empty (a gap means slots
--    in it were caught up, or missed if longer than the loader's CatchUpMinutes).
WITH p AS (
    SELECT PassId, StartedAt, CompletedAt, ErrorText,
           LAG(StartedAt) OVER (ORDER BY StartedAt) AS PrevStartedAt
      FROM core.DispatcherPass
     WHERE StartedAt >= DATEADD(MINUTE, -15, @Since)
)
SELECT PassId, PrevStartedAt, StartedAt, DATEDIFF(MINUTE, PrevStartedAt, StartedAt) AS GapMinutes,
       CompletedAt, ErrorText
  FROM p
 WHERE StartedAt >= @Since
   AND (DATEDIFF(MINUTE, PrevStartedAt, StartedAt) > 10 OR CompletedAt IS NULL OR ErrorText IS NOT NULL)
 ORDER BY StartedAt;
