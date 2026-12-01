-- =============================================================================
-- 005_CreateAdditionalProcesses.sql
-- Post-run dispatch hook. Lives in the platform database (whichever connection
-- string Platform:LoadLogConnectionString points at).
--
-- The host calls core.usp_RunAdditionalProcesses once per loader, immediately
-- after that loader finishes and before the run row is closed. It is the single
-- place to hang post-load work — refreshing a reporting table, rebuilding an
-- aggregate, kicking a downstream proc in another database.
--
-- Additive: this script does NOT modify 001-004. Run it against the platform
-- database AFTER 001-004. Idempotent / re-runnable.
-- =============================================================================

USE DataLoaderPlatform;
GO

-- ----------------------------------------------------------------------------
-- core.usp_RunAdditionalProcesses
--
-- @LoaderName  the LoaderId that just finished, e.g. 'Platts'. Matches
--              core.LoadLog.LoaderId and core.Param.LoaderName (same
--              VARCHAR(150) convention as core.Param). It must also equal
--              core.LoaderInfo.Name, or the real body runs nothing.
--
-- @RunId       the host run the loader ran under. NOTE THE GRAIN: this is one
--              id per host INVOCATION, not per loader — every loader in the
--              same run is passed the SAME @RunId with a different
--              @LoaderName. So @RunId alone does not identify this loader's
--              work; the PAIR does, and that pair is exactly the grain of
--              core.LoadLog, which carries both LoaderId and RunId. To see
--              what this loader just did:
--
--                  SELECT WorkUnitKey, RecordsProcessed, IsComplete, ErrorMessage
--                    FROM core.LoadLog
--                   WHERE LoaderId = @LoaderName AND RunId = @RunId;
--
--              core.LoaderRun holds the run itself, though its CompletedAtUtc
--              is still NULL here — this proc runs BEFORE the run is closed.
--
-- WHEN IT IS CALLED. After the loader succeeded AND after it failed (partial
-- data still landed, so post-processing is usually still wanted). It is NOT
-- called when the overlap guard skipped the loader (another process holds the
-- lock and is already doing this work), nor when the run was cancelled, nor
-- when Platform:RunAdditionalProcesses is false.
--
-- CONTRACT.
--   * Returns nothing. The host calls ExecuteNonQuery and ignores result sets.
--   * Raising an error here does NOT fail the loader or change the exit
--     code, but since 2026-12-01 it IS reported: the host puts it in the
--     failure email's "post-run processing" section. The real body (009)
--     raises once, after the last step, when any step failed. Failures are
--     also recorded per step in core.AdditionalProcesses_Log, which the
--     watchdog's ADDPROC_FAILED signal reads, and per run in
--     core.LoaderRun_Summary (HasAddProcErrors, AddProcFail).
--   * Bounded by Platform:AdditionalProcessesTimeoutSeconds (default 1800).
--     ONE budget for the whole chain of steps, not per step.
--     Exceeding it cancels the command and is logged, nothing more.
--   * MAY RUN CONCURRENTLY WITH ITSELF for different loaders when
--     Platform:MaxConcurrentLoaders > 1. Never for the same @LoaderName —
--     the overlap guard prevents that.
--   * Must tolerate being called for a loader it has no work for. The
--     real body (009) does nothing for a loader with no enabled
--     core.AdditionalProcesses rows.
--
-- ⚠ This script only creates a STUB, and only when the proc does not exist.
-- Production's real body (it runs core.AdditionalProcesses for the loader and
-- logs each step) lives in sql/Core/009_CaptureProdBaseline.sql. Until 2026-11-27 this batch was
-- CREATE OR ALTER with a no-op body, so re-running 005 on production would
-- have silently stopped every post-run merge (Platts, ICE, EOX, ...).
IF OBJECT_ID('core.usp_RunAdditionalProcesses', 'P') IS NULL
    EXEC (N'CREATE PROCEDURE core.usp_RunAdditionalProcesses
    @LoaderName VARCHAR(150),
    @RunId      UNIQUEIDENTIFIER
AS
BEGIN
    SET NOCOUNT ON;
    RETURN;   -- stub; sql/Core/009 replaces it with the real dispatch
END');
GO
