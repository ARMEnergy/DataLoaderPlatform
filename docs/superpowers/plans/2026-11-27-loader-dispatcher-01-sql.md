# Loader Dispatcher — Plan 1: SQL foundation

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Put every database object the dispatcher needs into the repo: the prod-only objects it depends on, the widened watchdog signal list, the dispatcher's tables and procedures, its rollback-only tests, and the schedule seed.

**Architecture:** Four SQL scripts in `sql/Core/` (`009` capture of prod-only objects, `010` dispatcher objects, `011` seed, plus edits to `005`/`007`/`008`) and one rollback-only test script. Every script is re-runnable and creation-guarded. Nothing here is run against `ARMH-OPSDB01`: the owner runs the scripts on DEV, then PROD, from the hand-over commands in Task 9.

**Tech Stack:** T-SQL (SQL Server 2019+, `datetimeoffset`, `AT TIME ZONE`), ScriptDom parse check (`scripts\Test-SqlParses.ps1`), xUnit pin tests in `tests/DataLoader.Core.Tests`.

**Spec:** `docs/superpowers/specs/2026-11-27-loader-dispatcher-design.md`. Part A overrides Part B.

**Rules that apply to every task (from CLAUDE.md):**
- 🔒 Never write to `ARMH-OPSDB01`. Read-only `SELECT`s and catalog queries are fine. Every script in this plan is handed to the owner, never run by you.
- Every `.sql` file starts with `USE DataLoaderPlatform;` then `GO` (only a header comment may come before it).
- Parse-check every SQL change with `.\scripts\Test-SqlParses.ps1 -Path sql\Core` before saying it is done.
- All new times are US Central `datetimeoffset(0)`: `SYSDATETIMEOFFSET() AT TIME ZONE 'Central Standard Time'`.
- `THROW` numbers: 51000-51099 for the objects, 51900-51999 for the test script.

---

## File structure

| File | Action | Responsibility |
|---|---|---|
| `sql/Core/009_CaptureProdBaseline.sql` | Create | Prod-only objects the platform already depends on: `core.LoaderRun.LoaderRunId`, `core.LoaderRun_Summary`, `core.LoaderInfo` (+ names), `core.AdditionalProcesses`, `core.AdditionalProcesses_Log`, the real `core.usp_RunAdditionalProcesses`. No-op on prod. |
| `sql/Core/005_CreateAdditionalProcesses.sql` | Modify | Create a stub proc only when the proc is missing, so re-running 005 can never replace prod's real body. |
| `sql/Core/007_CreateWatchdogFindings.sql` | Modify | Allow `DISPATCHER_SILENT`/`DISPATCH_FAILED` (table + re-apply block); proc body identical to 008's. |
| `sql/Core/008_WatchdogDataVolume.sql` | Modify | `DISPATCH_FAILED` closes like `FAILED`. |
| `tests/DataLoader.Core.Tests/WatchdogProcScriptsInSyncTests.cs` | Create | Pins: 007 and 008 define the same proc; both signal lists include the new signals; the `DISPATCH_FAILED` closing rule. |
| `sql/Core/010_CreateLoaderDispatcher.sql` | Create | Lookups, `core.LoaderSchedule` (+ trigger), `core.LoaderScheduleCron`, `core.LoaderRunRequest`, `core.DispatcherPass`, `core.usp_RequestLoaderRun`, the `core.usp_Dispatcher*` procs. |
| `sql/Core/tests/010_LoaderDispatcher.Tests.sql` | Create | Rollback-only behaviour tests for 010 (DEV only). |
| `sql/Core/011_SeedLoaderSchedules.sql` | Create | Insert-if-missing schedule rows (source 1) and cron lines for the 23 loaders. |
| `tests/DataLoader.Core.Tests/DispatcherSqlContractTests.cs` | Create | Pins: lookup ids in 010, seed covers exactly the 23 loaders, every seed cron line has 5 fields. |

---

### Task 0: Branch

- [ ] **Step 1: Create the feature branch from `master`**

Run:
```bash
git checkout master
git pull --ff-only
git checkout -b feature/loader-dispatcher
```
Expected: `Switched to a new branch 'feature/loader-dispatcher'`.

---

### Task 1: Capture prod-only objects (`009_CaptureProdBaseline.sql`)

**Files:**
- Create: `sql/Core/009_CaptureProdBaseline.sql`

Facts read from production on 2026-11-27 (read-only):
- `core.LoaderRun` has a 6th column `LoaderRunId int IDENTITY NOT NULL` (not a key).
- `core.LoaderRun_Summary`: `Id int IDENTITY`, `LoaderRunId int` (clustered PK, system-named in prod), then 15 nullable columns listed below.
- `core.LoaderInfo`: `Id int IDENTITY` (`PK_LoaderInfo`), `Name varchar(150) NOT NULL` (`UK_LoaderInfo_Name`), `Description varchar(1500) NULL`.
- `core.AdditionalProcesses`: `Id int IDENTITY`, `LoaderId int` (FK `FK_AdditionalProcesses_LoaderInfo`), `ProcessText nvarchar(500)`, `ProcessOrder smallint`, `Enabled bit DEFAULT 1`; PK `PK_AdditionalProcesses (LoaderId, ProcessOrder)`. Prod also carries a redundant unique index `UC_AdditionalProcesses_LoaderId_ProcessOrder` on the same columns; it is deliberately not recreated.
- `core.AdditionalProcesses_Log`: heap, `Id int IDENTITY`, `LoaderRunId int`, `APId int`, `StartTime datetime`, `EndTime datetime`, `IsComplete bit`, `ErrorMessage nvarchar(4000)`, all nullable except `Id`.

- [ ] **Step 1: Write the script**

Create `sql/Core/009_CaptureProdBaseline.sql` with exactly this content:

```sql
-- =============================================================================
-- 009_CaptureProdBaseline.sql
-- Objects that exist in production (ARMH-OPSDB01/DataLoaderPlatform) but were
-- never in the repo. Captured from the live catalog on 2026-11-27 (read-only).
--
--   core.LoaderRun.LoaderRunId     identity column prod added to the 001 table
--   core.LoaderRun_Summary         one row per loader run (Central times)
--   core.LoaderInfo                loader id <-> name (FK target for 010)
--   core.AdditionalProcesses       post-run steps per loader
--   core.AdditionalProcesses_Log   one row per step per run
--   core.usp_RunAdditionalProcesses  the REAL body (005 only ever had a stub)
--
-- Every table is creation-guarded, so on production this script changes
-- nothing except re-issuing the proc with the body it already has. On a fresh
-- or DEV database it builds what the dispatcher (010) and the watchdog read.
--
-- Run AFTER 001-008. Idempotent / re-runnable.
-- =============================================================================

USE DataLoaderPlatform;
GO

SET ANSI_NULLS ON;
GO
SET QUOTED_IDENTIFIER ON;
GO

IF COL_LENGTH('core.LoaderRun', 'LoaderRunId') IS NULL
    ALTER TABLE core.LoaderRun ADD LoaderRunId INT IDENTITY(1, 1) NOT NULL;
GO

IF OBJECT_ID('core.LoaderRun_Summary', 'U') IS NULL
BEGIN
    CREATE TABLE core.LoaderRun_Summary
    (
        Id               INT          IDENTITY(1, 1) NOT NULL,
        LoaderRunId      INT          NOT NULL CONSTRAINT PK_LoaderRun_Summary PRIMARY KEY CLUSTERED,
        LoaderName       VARCHAR(150) NULL,
        StartTime        DATETIME     NULL,   -- US Central (prod's usp_CompleteLoaderRun converts)
        EndTime          DATETIME     NULL,
        Success          BIT          NULL,
        UnitsPass        INT          NULL,
        UnitsFail        INT          NULL,
        UnitsTotal       INT          NULL,
        TotalRecords     INT          NULL,
        HasErrors        BIT          NULL,
        AddProcRan       BIT          NULL,
        HasAddProcErrors BIT          NULL,
        AddProcPass      INT          NULL,
        AddProcFail      INT          NULL,
        AddProcStartTime DATETIME     NULL,
        AddProcEndTime   DATETIME     NULL
    );
END
GO

IF OBJECT_ID('core.LoaderInfo', 'U') IS NULL
BEGIN
    CREATE TABLE core.LoaderInfo
    (
        Id          INT           IDENTITY(1, 1) NOT NULL CONSTRAINT PK_LoaderInfo PRIMARY KEY CLUSTERED,
        Name        VARCHAR(150)  NOT NULL CONSTRAINT UK_LoaderInfo_Name UNIQUE,
        Description VARCHAR(1500) NULL
    );
END
GO

-- Names only; ids are whatever IDENTITY gives on this server. Every consumer
-- looks a loader up BY NAME. A no-op on production (all 26 exist).
INSERT core.LoaderInfo (Name)
SELECT n.Name
  FROM (VALUES ('Platts'), ('Criterion'), ('IHSPointLogic'), ('EOX'), ('OPIS'), ('AGSI'),
               ('EvolutionMarkets'), ('ICE'), ('OilX'), ('CWG'), ('Argus'), ('IIR'), ('NGX'),
               ('NGI'), ('ModernCommodities'), ('Marex'), ('CME'), ('EnergyAspects'), ('Vulcan'),
               ('StormVista'), ('Genscape'), ('EIA'), ('NUCORE'), ('GridStatusIO'), ('PJM'), ('MISO'))
       AS n (Name)
 WHERE NOT EXISTS (SELECT 1 FROM core.LoaderInfo AS li WHERE li.Name = n.Name);
GO

IF OBJECT_ID('core.AdditionalProcesses', 'U') IS NULL
BEGIN
    CREATE TABLE core.AdditionalProcesses
    (
        Id           INT           IDENTITY(1, 1) NOT NULL,
        LoaderId     INT           NOT NULL
            CONSTRAINT FK_AdditionalProcesses_LoaderInfo REFERENCES core.LoaderInfo (Id),
        ProcessText  NVARCHAR(500) NOT NULL,
        ProcessOrder SMALLINT      NOT NULL,
        Enabled      BIT           NOT NULL CONSTRAINT DF_AdditionalProcesses_Enabled DEFAULT (1),
        CONSTRAINT PK_AdditionalProcesses PRIMARY KEY CLUSTERED (LoaderId, ProcessOrder)
    );
END
GO

IF OBJECT_ID('core.AdditionalProcesses_Log', 'U') IS NULL
BEGIN
    CREATE TABLE core.AdditionalProcesses_Log
    (
        Id           INT            IDENTITY(1, 1) NOT NULL,
        LoaderRunId  INT            NULL,
        APId         INT            NULL,
        StartTime    DATETIME       NULL,
        EndTime      DATETIME       NULL,
        IsComplete   BIT            NULL,
        ErrorMessage NVARCHAR(4000) NULL
    );
END
GO

-- ----------------------------------------------------------------------------
-- core.usp_RunAdditionalProcesses -- production's body, verbatim (2026-11-27).
-- Called by the host after every loader (SqlAdditionalProcessRunner). Runs each
-- enabled core.AdditionalProcesses row for the loader in ProcessOrder, logs
-- each to core.AdditionalProcesses_Log, and never raises: a failing step is
-- logged and the next one still runs. Totals land on core.LoaderRun_Summary.
-- ----------------------------------------------------------------------------
CREATE OR ALTER PROCEDURE core.usp_RunAdditionalProcesses
    @LoaderName VARCHAR(150),
    @RunId      UNIQUEIDENTIFIER
AS
BEGIN
    SET NOCOUNT ON;

    DECLARE @LoaderRunId INT,
            @LoaderId INT,
            @ProcessOrder SMALLINT,
            @ProcessText NVARCHAR(500),
            @APId INT,
            @LogId INT,
            @SQL NVARCHAR(MAX),
            @HasErrors BIT = 0,
            @CountPass INT = 0,
            @CountFail INT = 0

    SELECT @LoaderRunId = LoaderRunId
        FROM core.LoaderRun
        WHERE RunId = @RunId

    SELECT @LoaderId = Id
        FROM core.LoaderInfo
        WHERE Name = @LoaderName

    UPDATE core.LoaderRun_Summary
        SET AddProcStartTime = GETDATE()
        WHERE LoaderRunId = @LoaderRunId AND LoaderName = @LoaderName

    SET @ProcessOrder = 0
    WHILE EXISTS (SELECT TOP (1) 1 FROM core.AdditionalProcesses WHERE LoaderId = @LoaderId AND ProcessOrder > @ProcessOrder AND Enabled = 1)
        BEGIN
            SET @ProcessText = NULL
            SET @APId = NULL
            SELECT TOP (1)  @ProcessOrder = ProcessOrder,
                            @ProcessText = ProcessText,
                            @APId = Id
                FROM core.AdditionalProcesses
                WHERE ProcessOrder > @ProcessOrder AND LoaderId = @LoaderId AND Enabled = 1
                ORDER BY ProcessOrder ASC

            INSERT INTO core.AdditionalProcesses_Log (LoaderRunId, APId, StartTime)
                VALUES (@LoaderRunId, @APId, GETDATE())

            SET @LogId = SCOPE_IDENTITY()

            BEGIN TRY
                SET @SQL = 'EXEC ' + @ProcessText
                EXEC (@SQL)

                UPDATE core.AdditionalProcesses_Log
                    SET EndTime = GETDATE(),
                        IsComplete = 1
                    WHERE Id = @LogId

                SET @CountPass = @CountPass + 1
            END TRY
            BEGIN CATCH
                SET @HasErrors = 1

                DECLARE @ErrorMessage NVARCHAR(4000)

                SET @ErrorMessage = ERROR_MESSAGE()

                UPDATE core.AdditionalProcesses_Log
                    SET EndTime = GETDATE(),
                        IsComplete = 0,
                        ErrorMessage = LEFT(@ErrorMessage, 4000)
                    WHERE Id = @LogId

                 SET @CountFail = @CountFail + 1
            END CATCH

        END

    UPDATE core.LoaderRun_Summary
        SET AddProcRan = 1,
            HasAddProcErrors = @HasErrors,
            AddProcPass = @CountPass,
            AddProcFail = @CountFail,
            AddProcEndTime = GETDATE()
        WHERE LoaderRunId = @LoaderRunId AND LoaderName = @LoaderName

END
GO
```

- [ ] **Step 2: Parse-check**

Run: `.\scripts\Test-SqlParses.ps1 -Path sql\Core`
Expected: every file reported as parsing, including `009_CaptureProdBaseline.sql`, and exit code 0.

- [ ] **Step 3: Verify against production (read-only)**

Run this PowerShell (SELECTs only). It compares the proc body ignoring whitespace and the `CREATE`/`CREATE OR ALTER` keyword, and the column lists of the five tables against the script:

```powershell
$c = New-Object System.Data.SqlClient.SqlConnection "Server=ARMH-OPSDB01;Database=DataLoaderPlatform;Integrated Security=SSPI;TrustServerCertificate=True"; $c.Open()
$cmd = $c.CreateCommand(); $cmd.CommandText = "SELECT OBJECT_DEFINITION(OBJECT_ID('core.usp_RunAdditionalProcesses'))"
$prod = [string]$cmd.ExecuteScalar()
$cmd.CommandText = "SELECT OBJECT_NAME(object_id) + '.' + name + ':' + TYPE_NAME(user_type_id) + '(' + CAST(max_length AS varchar) + ')' + CASE is_nullable WHEN 1 THEN ' NULL' ELSE ' NOT NULL' END FROM sys.columns WHERE object_id IN (OBJECT_ID('core.LoaderRun'),OBJECT_ID('core.LoaderRun_Summary'),OBJECT_ID('core.LoaderInfo'),OBJECT_ID('core.AdditionalProcesses'),OBJECT_ID('core.AdditionalProcesses_Log')) ORDER BY object_id, column_id"
$r = $cmd.ExecuteReader(); $cols = while ($r.Read()) { $r.GetString(0) }; $r.Close(); $c.Close()
$repo = Get-Content sql\Core\009_CaptureProdBaseline.sql -Raw
$repoProc = [regex]::Match($repo, '(?s)CREATE OR ALTER PROCEDURE core\.usp_RunAdditionalProcesses.*?\nEND\r?\n').Value
function Norm($s) { ($s -replace 'CREATE\s+(OR\s+ALTER\s+)?PROCEDURE', 'CREATE PROCEDURE' -replace '\[|\]', '' -replace '\s+', ' ').Trim() }
"proc identical (whitespace-insensitive): " + ((Norm $prod) -eq (Norm $repoProc))
$cols
```
Expected: `proc identical (whitespace-insensitive): True`, and a column list that matches the script's `CREATE TABLE` statements column for column (`ProcessText:nvarchar(1000)` is 500 characters; `ErrorMessage:nvarchar(8000)` is 4000).
If the proc is not identical, copy prod's text into the script and run the check again. Do not "fix" prod's body here.

- [ ] **Step 4: Commit**

```bash
git add sql/Core/009_CaptureProdBaseline.sql
git commit -m "Capture prod-only core objects in sql/Core/009"
```

---

### Task 2: Make 005 unable to overwrite the real hook

**Files:**
- Modify: `sql/Core/005_CreateAdditionalProcesses.sql` (the `CREATE OR ALTER PROCEDURE core.usp_RunAdditionalProcesses` batch, lines 61-81)

- [ ] **Step 1: Replace the proc batch**

Replace everything from `CREATE OR ALTER PROCEDURE core.usp_RunAdditionalProcesses` through its closing `GO` with:

```sql
-- ⚠ Stub ONLY when the proc does not exist. Production's real body (it runs
-- core.AdditionalProcesses for the loader and logs each step) lives in
-- sql/Core/009_CaptureProdBaseline.sql. Until 2026-11-27 this batch was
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
```

Also change the header's last paragraph line `-- The body below is a SKELETON. Replace it with the real dispatch.` to:
`-- The real body is in sql/Core/009_CaptureProdBaseline.sql; this script only creates a stub when none exists.`

- [ ] **Step 2: Parse-check and run the affected tests**

Run: `.\scripts\Test-SqlParses.ps1 -Path sql\Core`
Expected: exit 0.
Run: `dotnet test tests/DataLoader.Core.Tests/DataLoader.Core.Tests.csproj -c Release --filter "FullyQualifiedName~PlatformHostTests"`
Expected: all pass (these tests reference the proc name only, not 005's body).

- [ ] **Step 3: Commit**

```bash
git add sql/Core/005_CreateAdditionalProcesses.sql
git commit -m "Stop sql/Core/005 from replacing the real usp_RunAdditionalProcesses"
```

---

### Task 3: Watchdog SQL accepts the dispatcher signals (007, 008)

**Files:**
- Create: `tests/DataLoader.Core.Tests/WatchdogProcScriptsInSyncTests.cs`
- Modify: `sql/Core/007_CreateWatchdogFindings.sql` (CHECK at lines 124-125; new batch after the `CREATE TABLE core.WatchdogFinding` batch's `GO` at line 137; proc at lines 213-387)
- Modify: `sql/Core/008_WatchdogDataVolume.sql` (proc at lines 80-261)

- [ ] **Step 1: Write the failing tests**

Create `tests/DataLoader.Core.Tests/WatchdogProcScriptsInSyncTests.cs`:

```csharp
using System.Text.RegularExpressions;
using Xunit;

namespace DataLoader.Core.Tests;

/// <summary>
/// sql/Core/007 and 008 both define core.usp_RecordWatchdogPass. Until 2026-11-27 they
/// differed, so re-running 007 after 008 silently reverted the proc. They now carry the SAME
/// body; these tests keep it that way and pin the dispatcher signals (spec Part A.9).
/// </summary>
public sealed class WatchdogProcScriptsInSyncTests
{
    private static string RepoFile(params string[] parts) =>
        Path.Combine(new[] { AppContext.BaseDirectory, "..", "..", "..", "..", ".." }.Concat(parts).ToArray());

    private static string Sql(string file) =>
        File.ReadAllText(RepoFile("sql", "Core", file)).Replace("\r\n", "\n");

    private static string ProcBatch(string file)
    {
        var m = Regex.Match(Sql(file),
            @"CREATE OR ALTER PROCEDURE core\.usp_RecordWatchdogPass\b.*?\nGO\b", RegexOptions.Singleline);
        Assert.True(m.Success, $"core.usp_RecordWatchdogPass not found in {file}");
        return m.Value;
    }

    [Fact]
    public void Sql007And008_DefineTheSameRecordWatchdogPass()
    {
        Assert.Equal(ProcBatch("008_WatchdogDataVolume.sql"), ProcBatch("007_CreateWatchdogFindings.sql"));
    }

    [Fact]
    public void RecordWatchdogPass_ClosesDispatchFailedLikeFailed()
    {
        Assert.Matches(new Regex(
            @"WHEN\s+w\.Signal\s+IN\s*\(\s*'FAILED'\s*,\s*'DISPATCH_FAILED'\s*\)\s+THEN\s+CASE\s+WHEN\s+h\.ResolutionReason\s+IN\s*\(\s*'SelfHealed'\s*,\s*'AgedOutUnresolved'\s*\)",
            RegexOptions.IgnoreCase), ProcBatch("008_WatchdogDataVolume.sql"));
    }

    [Fact]
    public void Sql007_AllowsTheDispatcherSignals_InTheTableAndInTheReapplyBlock()
    {
        var lists = Regex.Matches(Sql("007_CreateWatchdogFindings.sql"),
            @"CK_WatchdogFinding_Signal\s+CHECK\s*\(\s*Signal\s+IN\s*\((?<l>[^)]*)\)", RegexOptions.IgnoreCase);

        Assert.Equal(2, lists.Count);   // CREATE TABLE + the re-apply block
        foreach (Match m in lists)
        {
            Assert.Contains("'DISPATCHER_SILENT'", m.Groups["l"].Value);
            Assert.Contains("'DISPATCH_FAILED'", m.Groups["l"].Value);
            Assert.Contains("'DATA_VOLUME'", m.Groups["l"].Value);
        }
    }
}
```

- [ ] **Step 2: Run the tests to verify they fail**

Run: `dotnet test tests/DataLoader.Core.Tests/DataLoader.Core.Tests.csproj -c Release --filter "FullyQualifiedName~WatchdogProcScriptsInSyncTests"`
Expected: 3 FAIL (procs differ; no `DISPATCH_FAILED` rule; one signal list without the new signals).

- [ ] **Step 3: Widen the CHECK in 007's `CREATE TABLE`**

In `sql/Core/007_CreateWatchdogFindings.sql` replace:
```sql
        CONSTRAINT CK_WatchdogFinding_Signal CHECK (Signal IN
            ('OVERDUE', 'STUCK', 'FAILED', 'MISCONFIGURED', 'DEGRADED', 'DATA_VOLUME', 'DATA_STALE')),
```
with:
```sql
        CONSTRAINT CK_WatchdogFinding_Signal CHECK (Signal IN
            ('OVERDUE', 'STUCK', 'FAILED', 'MISCONFIGURED', 'DEGRADED', 'DATA_VOLUME', 'DATA_STALE',
             'DISPATCHER_SILENT', 'DISPATCH_FAILED')),
```

- [ ] **Step 4: Add the re-apply batch to 007**

Directly after the `GO` that ends the `CREATE TABLE core.WatchdogFinding` batch (line 137), insert:

```sql

-- ----------------------------------------------------------------------------
-- Re-apply CK_WatchdogFinding_Signal on a table that already exists. The
-- CREATE TABLE above is creation-guarded, so on a live database it never runs
-- and the signal list would stay the old one. Dropped and re-added only when
-- the dispatcher signals are missing, so re-running is a no-op. WITH CHECK:
-- every existing row already uses one of the older codes, so it validates.
-- (Loader dispatcher, 2026-11-27: DISPATCHER_SILENT, DISPATCH_FAILED.)
-- ----------------------------------------------------------------------------
IF OBJECT_ID('core.WatchdogFinding', 'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1
                     FROM sys.check_constraints
                    WHERE parent_object_id = OBJECT_ID('core.WatchdogFinding')
                      AND name = N'CK_WatchdogFinding_Signal'
                      AND definition LIKE N'%DISPATCH[_]FAILED%')
BEGIN
    IF EXISTS (SELECT 1 FROM sys.check_constraints
                WHERE parent_object_id = OBJECT_ID('core.WatchdogFinding')
                  AND name = N'CK_WatchdogFinding_Signal')
        ALTER TABLE core.WatchdogFinding DROP CONSTRAINT CK_WatchdogFinding_Signal;

    ALTER TABLE core.WatchdogFinding WITH CHECK ADD CONSTRAINT CK_WatchdogFinding_Signal CHECK (Signal IN
        ('OVERDUE', 'STUCK', 'FAILED', 'MISCONFIGURED', 'DEGRADED', 'DATA_VOLUME', 'DATA_STALE',
         'DISPATCHER_SILENT', 'DISPATCH_FAILED'));
END
GO
```

- [ ] **Step 5: Add the `DISPATCH_FAILED` rule to 008's proc**

In `sql/Core/008_WatchdogDataVolume.sql`, inside `core.usp_RecordWatchdogPass`, replace:
```sql
                   WHEN w.Signal = 'FAILED' THEN
```
with:
```sql
                   WHEN w.Signal IN ('FAILED', 'DISPATCH_FAILED') THEN
```
and in 008's header comment block that lists the closing rules (the `-- * DATA_STALE is reserved: closes NotDetected.` line), add directly after it:
```sql
-- * DISPATCH_FAILED (2026-11-27) closes like FAILED: SelfHealed when the caller
--   hints a later Started request for the loader, otherwise AgedOutUnresolved.
--   DISPATCHER_SILENT closes NotDetected (the ELSE branch).
-- * 007 carries this SAME proc body (WatchdogProcScriptsInSyncTests), so running
--   007 after 008 no longer reverts it.
```
Remove the now-false sentence in 008's header that says re-running 007 after 008 reverts the proc (search for `reverts the proc`).

- [ ] **Step 6: Copy 008's proc into 007**

Replace 007's batch from `CREATE OR ALTER PROCEDURE core.usp_RecordWatchdogPass` through its closing `GO` with the identical batch from 008. Do it mechanically so the text is byte-identical:

```powershell
$p7 = 'sql\Core\007_CreateWatchdogFindings.sql'; $p8 = 'sql\Core\008_WatchdogDataVolume.sql'
$s7 = [IO.File]::ReadAllText($p7); $s8 = [IO.File]::ReadAllText($p8)
$rx = [regex]'(?s)CREATE OR ALTER PROCEDURE core\.usp_RecordWatchdogPass\b.*?\r?\nGO\b'
$new = $rx.Replace($s7, $rx.Match($s8).Value.Replace('$', '$$'), 1)
[IO.File]::WriteAllText((Resolve-Path $p7), $new, (New-Object Text.UTF8Encoding($false)))
```
Then, in 007's header comment above the proc (the line `-- core.usp_RecordWatchdogPass -- called once per pass by SqlWatchdogFindingSink.`), add below it:
```sql
-- The body is kept IDENTICAL to sql/Core/008's (WatchdogProcScriptsInSyncTests);
-- change both or neither. The closing rules are documented in 008's header.
```
Check the file's original encoding first (`git diff --stat` after the write must show only the intended lines changed; if every line shows as changed, the line endings or BOM changed — restore with `git checkout -- sql/Core/007_CreateWatchdogFindings.sql` and redo the write keeping the original encoding).

- [ ] **Step 7: Run the tests to verify they pass**

Run: `dotnet test tests/DataLoader.Core.Tests/DataLoader.Core.Tests.csproj -c Release --filter "FullyQualifiedName~Watchdog"`
Expected: all PASS, including the existing `WatchdogFindingSinkTests` (TVP pins against 007) and `WatchdogVolumeMapperTests` (008 still has no `CREATE TABLE`/`CREATE TYPE`; KeepOpen rule unchanged).

- [ ] **Step 8: Parse-check**

Run: `.\scripts\Test-SqlParses.ps1 -Path sql\Core`
Expected: exit 0.

- [ ] **Step 9: Update the rollback-only watchdog test script's signal list**

`sql/Core/tests/007_WatchdogFindings.Tests.sql` passes `@All = 'OVERDUE,MISCONFIGURED,STUCK,FAILED,DEGRADED'`; leave it — it tests the existing signals and the proc's behaviour for them is unchanged. No edit.

- [ ] **Step 10: Commit**

```bash
git add tests/DataLoader.Core.Tests/WatchdogProcScriptsInSyncTests.cs sql/Core/007_CreateWatchdogFindings.sql sql/Core/008_WatchdogDataVolume.sql
git commit -m "Allow dispatcher watchdog signals; keep 007 and 008 proc bodies identical"
```

---

### Task 4: Dispatcher objects (`010_CreateLoaderDispatcher.sql`)

**Files:**
- Create: `sql/Core/010_CreateLoaderDispatcher.sql`

Design notes the code depends on:
- `datetimeoffset` compares and indexes by the instant, so the two 01:30s of the fall-back day are distinct slots and `MAX(DueAt)` is the latest instant.
- `usp_RequestLoaderRun`, `usp_DispatcherRecordSlot` and `usp_DispatcherCompleteRequest` open no transaction and do not `SET XACT_ABORT ON`: each is one statement (plus a duplicate-key retry), and leaving a caller's transaction committable after a refused request is what lets the rollback-only test script (Task 5) assert errors.
- The dispatcher takes its single-instance lock through the existing `core.usp_TryAcquireLoaderLock @LoaderId = 'Dispatcher'`, which builds exactly `DataLoader:Dispatcher` (no loader is named `Dispatcher`).

- [ ] **Step 1: Write the script**

Create `sql/Core/010_CreateLoaderDispatcher.sql`:

```sql
-- =============================================================================
-- 010_CreateLoaderDispatcher.sql
-- Database side of the loader dispatcher (DataLoader.Host.exe --dispatch).
-- Spec: docs/superpowers/specs/2026-11-27-loader-dispatcher-design.md
--
--   core.RunRequestType / RunRequestStatus / ScheduleSource   lookups (fixed ids)
--   core.LoaderSchedule        one row per schedulable loader (+ audit trigger)
--   core.LoaderScheduleCron    one row per cron line (Central wall clock)
--   core.LoaderRunRequest      every start: Scheduled, CatchUp, OnDemand
--   core.DispatcherPass        one row per dispatcher pass (heartbeat)
--   core.usp_RequestLoaderRun  the ONLY way in for other systems (DbaAgent)
--   core.usp_Dispatcher*       what DataLoader.Host.exe --dispatch calls
--
-- ⚠ TIMES ARE US CENTRAL datetimeoffset(0) (-06:00 CST / -05:00 CDT). The offset
-- is what keeps the repeated 01:00-02:00 hour on the fall-back day unambiguous;
-- comparisons and indexes use the instant. Older core tables keep their own
-- conventions (core.LoaderRun is UTC, core.LoaderRun_Summary is Central DATETIME).
--
-- THROW numbers 51000-51099. No grants here: DbaAgent's action/90_permissions.sql
-- grants EXECUTE on core.usp_RequestLoaderRun to DBExecutor; DBAgent reads through
-- db_datareader.
--
-- Requires 009 (core.LoaderInfo). Additive, creation-guarded, re-runnable.
-- =============================================================================

USE DataLoaderPlatform;
GO

SET ANSI_NULLS ON;
GO
SET QUOTED_IDENTIFIER ON;
GO

-- ----------------------------------------------------------------------------
-- Lookups. Ids are referenced by code (DispatcherIds.cs) -- never renumber.
-- ----------------------------------------------------------------------------
IF OBJECT_ID('core.RunRequestType', 'U') IS NULL
    CREATE TABLE core.RunRequestType
    (
        RunRequestTypeId TINYINT      NOT NULL CONSTRAINT PK_RunRequestType PRIMARY KEY,
        Code             VARCHAR(20)  NOT NULL CONSTRAINT UQ_RunRequestType_Code UNIQUE,
        Description      VARCHAR(200) NOT NULL
    );
GO
MERGE core.RunRequestType AS t
USING (VALUES (1, 'Scheduled', 'A cron slot came due on time'),
              (2, 'CatchUp',   'A missed slot, run late within CatchUpMinutes or recorded as skipped'),
              (3, 'OnDemand',  'Requested through core.usp_RequestLoaderRun (DbaAgent RERUN_LOADER, or a person)'))
      AS s (Id, Code, Description)
   ON t.RunRequestTypeId = s.Id
WHEN MATCHED AND (t.Code <> s.Code OR t.Description <> s.Description)
    THEN UPDATE SET Code = s.Code, Description = s.Description
WHEN NOT MATCHED BY TARGET
    THEN INSERT (RunRequestTypeId, Code, Description) VALUES (s.Id, s.Code, s.Description);
GO

IF OBJECT_ID('core.RunRequestStatus', 'U') IS NULL
    CREATE TABLE core.RunRequestStatus
    (
        RunRequestStatusId TINYINT      NOT NULL CONSTRAINT PK_RunRequestStatus PRIMARY KEY,
        Code               VARCHAR(20)  NOT NULL CONSTRAINT UQ_RunRequestStatus_Code UNIQUE,
        Description        VARCHAR(200) NOT NULL
    );
GO
MERGE core.RunRequestStatus AS t
USING (VALUES (1, 'Queued',  'Waiting for the dispatcher'),
              (2, 'Started', 'The dispatcher started it (process or task); NOT a statement that the load worked'),
              (3, 'Skipped', 'Not started; the reason is in Detail'),
              (4, 'Failed',  'The dispatcher tried to start it and could not; never retried automatically'))
      AS s (Id, Code, Description)
   ON t.RunRequestStatusId = s.Id
WHEN MATCHED AND (t.Code <> s.Code OR t.Description <> s.Description)
    THEN UPDATE SET Code = s.Code, Description = s.Description
WHEN NOT MATCHED BY TARGET
    THEN INSERT (RunRequestStatusId, Code, Description) VALUES (s.Id, s.Code, s.Description);
GO

IF OBJECT_ID('core.ScheduleSource', 'U') IS NULL
    CREATE TABLE core.ScheduleSource
    (
        ScheduleSourceId TINYINT      NOT NULL CONSTRAINT PK_ScheduleSource PRIMARY KEY,
        Code             VARCHAR(20)  NOT NULL CONSTRAINT UQ_ScheduleSource_Code UNIQUE,
        Description      VARCHAR(200) NOT NULL
    );
GO
MERGE core.ScheduleSource AS t
USING (VALUES (1, 'TaskScheduler', 'The \DLP\ task''s own trigger runs it; the dispatcher only starts its OnDemand requests, through the task'),
              (2, 'Dispatcher',    'The dispatcher runs it from core.LoaderScheduleCron, via <Name>.cmd'))
      AS s (Id, Code, Description)
   ON t.ScheduleSourceId = s.Id
WHEN MATCHED AND (t.Code <> s.Code OR t.Description <> s.Description)
    THEN UPDATE SET Code = s.Code, Description = s.Description
WHEN NOT MATCHED BY TARGET
    THEN INSERT (ScheduleSourceId, Code, Description) VALUES (s.Id, s.Code, s.Description);
GO

-- ----------------------------------------------------------------------------
-- core.LoaderSchedule
-- ----------------------------------------------------------------------------
IF OBJECT_ID('core.LoaderSchedule', 'U') IS NULL
    CREATE TABLE core.LoaderSchedule
    (
        LoaderId                INT               NOT NULL
            CONSTRAINT PK_LoaderSchedule PRIMARY KEY
            CONSTRAINT FK_LoaderSchedule_LoaderInfo REFERENCES core.LoaderInfo (Id),
        ScheduleSourceId        TINYINT           NOT NULL
            CONSTRAINT DF_LoaderSchedule_ScheduleSourceId DEFAULT (1)
            CONSTRAINT FK_LoaderSchedule_ScheduleSource REFERENCES core.ScheduleSource (ScheduleSourceId),
        -- Set by trg_LoaderSchedule_Audit whenever ScheduleSourceId changes. The
        -- dispatcher never catches up a slot at or before it.
        ScheduleSourceChangedAt DATETIMEOFFSET(0) NOT NULL
            CONSTRAINT DF_LoaderSchedule_ScheduleSourceChangedAt DEFAULT (SYSDATETIMEOFFSET() AT TIME ZONE 'Central Standard Time'),
        TaskName                NVARCHAR(260)     NULL,
        CatchUpMinutes          INT               NOT NULL CONSTRAINT DF_LoaderSchedule_CatchUpMinutes DEFAULT (120),
        IsEnabled               BIT               NOT NULL CONSTRAINT DF_LoaderSchedule_IsEnabled DEFAULT (1),
        ModifiedBy              SYSNAME           NOT NULL CONSTRAINT DF_LoaderSchedule_ModifiedBy DEFAULT (SUSER_SNAME()),
        ModifiedAt              DATETIMEOFFSET(0) NOT NULL
            CONSTRAINT DF_LoaderSchedule_ModifiedAt DEFAULT (SYSDATETIMEOFFSET() AT TIME ZONE 'Central Standard Time'),
        CONSTRAINT CK_LoaderSchedule_CatchUpMinutes CHECK (CatchUpMinutes BETWEEN 0 AND 1440),
        CONSTRAINT CK_LoaderSchedule_TaskNameRequired CHECK (ScheduleSourceId <> 1 OR TaskName IS NOT NULL),
        -- \DLP\ prefix (case-sensitive), then 1+ of letters, digits, space, _ and -.
        -- The dispatcher validates again before every start.
        CONSTRAINT CK_LoaderSchedule_TaskName CHECK (
            TaskName IS NULL
            OR (    LEN(TaskName) > 5
                AND LEFT(TaskName COLLATE Latin1_General_BIN2, 5) = N'\DLP\' COLLATE Latin1_General_BIN2
                AND SUBSTRING(TaskName, 6, 260) COLLATE Latin1_General_BIN2 NOT LIKE N'%[^A-Za-z0-9 _-]%'
                AND RIGHT(TaskName, 1) <> N' '))
    );
GO

CREATE OR ALTER TRIGGER core.trg_LoaderSchedule_Audit
ON core.LoaderSchedule
AFTER UPDATE
AS
BEGIN
    SET NOCOUNT ON;
    IF NOT EXISTS (SELECT 1 FROM inserted) RETURN;

    DECLARE @Now DATETIMEOFFSET(0) = SYSDATETIMEOFFSET() AT TIME ZONE 'Central Standard Time';

    -- Direct recursion is off by default (RECURSIVE_TRIGGERS OFF), so this
    -- UPDATE does not re-fire the trigger.
    UPDATE s
       SET ModifiedBy = SUSER_SNAME(),
           ModifiedAt = @Now,
           ScheduleSourceChangedAt = CASE WHEN i.ScheduleSourceId <> d.ScheduleSourceId
                                          THEN @Now ELSE i.ScheduleSourceChangedAt END
      FROM core.LoaderSchedule AS s
      JOIN inserted AS i ON i.LoaderId = s.LoaderId
      JOIN deleted  AS d ON d.LoaderId = s.LoaderId;
END
GO

-- ----------------------------------------------------------------------------
-- core.LoaderScheduleCron -- 5-field cron, US Central WALL CLOCK all year.
-- Validated by the dispatcher (Cronos); a bad line is skipped and reported.
-- ----------------------------------------------------------------------------
IF OBJECT_ID('core.LoaderScheduleCron', 'U') IS NULL
    CREATE TABLE core.LoaderScheduleCron
    (
        LoaderScheduleCronId INT          IDENTITY(1, 1) NOT NULL CONSTRAINT PK_LoaderScheduleCron PRIMARY KEY,
        LoaderId             INT          NOT NULL
            CONSTRAINT FK_LoaderScheduleCron_LoaderSchedule REFERENCES core.LoaderSchedule (LoaderId),
        CronExpression       VARCHAR(100) NOT NULL,
        CONSTRAINT UQ_LoaderScheduleCron UNIQUE (LoaderId, CronExpression)
    );
GO

-- ----------------------------------------------------------------------------
-- core.LoaderRunRequest
-- ----------------------------------------------------------------------------
IF OBJECT_ID('core.LoaderRunRequest', 'U') IS NULL
    CREATE TABLE core.LoaderRunRequest
    (
        RequestId          BIGINT            IDENTITY(1, 1) NOT NULL CONSTRAINT PK_LoaderRunRequest PRIMARY KEY,
        LoaderId           INT               NOT NULL
            CONSTRAINT FK_LoaderRunRequest_LoaderInfo REFERENCES core.LoaderInfo (Id),
        RunRequestTypeId   TINYINT           NOT NULL
            CONSTRAINT FK_LoaderRunRequest_RunRequestType REFERENCES core.RunRequestType (RunRequestTypeId),
        RunRequestStatusId TINYINT           NOT NULL
            CONSTRAINT DF_LoaderRunRequest_RunRequestStatusId DEFAULT (1)
            CONSTRAINT FK_LoaderRunRequest_RunRequestStatus REFERENCES core.RunRequestStatus (RunRequestStatusId),
        DueAt              DATETIMEOFFSET(0) NULL,   -- the cron slot (Scheduled/CatchUp); NULL for OnDemand
        Reason             NVARCHAR(1000)    NULL,
        RequestedBy        SYSNAME           NOT NULL CONSTRAINT DF_LoaderRunRequest_RequestedBy DEFAULT (SUSER_SNAME()),
        RequestedAt        DATETIMEOFFSET(0) NOT NULL
            CONSTRAINT DF_LoaderRunRequest_RequestedAt DEFAULT (SYSDATETIMEOFFSET() AT TIME ZONE 'Central Standard Time'),
        ProposalId         BIGINT            NULL,   -- DBAdmin.action.Proposal.ProposalId; no FK (other database)
        StartedAt          DATETIMEOFFSET(0) NULL,   -- when it was started, skipped or failed
        Detail             NVARCHAR(2000)    NULL,
        ProcessId          INT               NULL,   -- the launcher process (source 2 only)
        ProcessStartedAt   DATETIMEOFFSET(3) NULL,   -- its creation time: tells a reused process id apart
        KilledAt           DATETIMEOFFSET(0) NULL,   -- set when the dispatcher killed it at its run deadline
        CONSTRAINT CK_LoaderRunRequest_DueAt CHECK (
               (RunRequestTypeId = 3 AND DueAt IS NULL)
            OR (RunRequestTypeId IN (1, 2) AND DueAt IS NOT NULL))
    );
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID('core.LoaderRunRequest') AND name = 'UX_LoaderRunRequest_Slot')
    -- A slot is handled at most once, even across a crash and a retry.
    CREATE UNIQUE INDEX UX_LoaderRunRequest_Slot
        ON core.LoaderRunRequest (LoaderId, DueAt) WHERE DueAt IS NOT NULL;
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID('core.LoaderRunRequest') AND name = 'UX_LoaderRunRequest_OneQueued')
    -- At most one Queued request per loader.
    CREATE UNIQUE INDEX UX_LoaderRunRequest_OneQueued
        ON core.LoaderRunRequest (LoaderId) WHERE RunRequestStatusId = 1;
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID('core.LoaderRunRequest') AND name = 'IX_LoaderRunRequest_Queue')
    CREATE INDEX IX_LoaderRunRequest_Queue
        ON core.LoaderRunRequest (RunRequestStatusId, RequestedAt);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID('core.LoaderRunRequest') AND name = 'IX_LoaderRunRequest_History')
    CREATE INDEX IX_LoaderRunRequest_History
        ON core.LoaderRunRequest (LoaderId, RequestedAt DESC);
GO

-- ----------------------------------------------------------------------------
-- core.DispatcherPass -- MAX(StartedAt) is the dispatcher heartbeat.
-- ----------------------------------------------------------------------------
IF OBJECT_ID('core.DispatcherPass', 'U') IS NULL
    CREATE TABLE core.DispatcherPass
    (
        PassId          BIGINT            IDENTITY(1, 1) NOT NULL CONSTRAINT PK_DispatcherPass PRIMARY KEY,
        StartedAt       DATETIMEOFFSET(0) NOT NULL,
        CompletedAt     DATETIMEOFFSET(0) NULL,
        HostName        NVARCHAR(128)     NOT NULL,
        AppVersion      VARCHAR(50)       NULL,   -- the Releases\ folder name
        RequestsCreated INT               NOT NULL CONSTRAINT DF_DispatcherPass_RequestsCreated DEFAULT (0),
        Started         INT               NOT NULL CONSTRAINT DF_DispatcherPass_Started DEFAULT (0),
        Skipped         INT               NOT NULL CONSTRAINT DF_DispatcherPass_Skipped DEFAULT (0),
        Failed          INT               NOT NULL CONSTRAINT DF_DispatcherPass_Failed DEFAULT (0),
        Killed          INT               NOT NULL CONSTRAINT DF_DispatcherPass_Killed DEFAULT (0),
        ErrorText       NVARCHAR(2000)    NULL
    );
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID('core.DispatcherPass') AND name = 'IX_DispatcherPass_StartedAt')
    CREATE INDEX IX_DispatcherPass_StartedAt ON core.DispatcherPass (StartedAt) INCLUDE (CompletedAt);
GO

-- ----------------------------------------------------------------------------
-- core.usp_RequestLoaderRun -- queue an on-demand run. The only entry point for
-- other systems. Returns the new request as one result set.
--   51001 neither or both of @LoaderName/@LoaderId
--   51002 unknown loader (name compared exactly: binary, same length)
--   51003 the loader has no core.LoaderSchedule row
--   51004 the loader's schedule is disabled
--   51005 the loader already has a Queued request
-- Does NOT check whether the loader is running (the dispatcher does).
-- ----------------------------------------------------------------------------
CREATE OR ALTER PROCEDURE core.usp_RequestLoaderRun
    @LoaderName NVARCHAR(150)  = NULL,
    @LoaderId   INT            = NULL,
    @Reason     NVARCHAR(1000) = NULL,
    @ProposalId BIGINT         = NULL
AS
BEGIN
    SET NOCOUNT ON;

    DECLARE @Msg NVARCHAR(2048), @Id INT, @Name VARCHAR(150), @HasSchedule BIT = 0,
            @IsEnabled BIT, @NewId BIGINT, @Existing BIGINT;

    IF (@LoaderName IS NULL AND @LoaderId IS NULL) OR (@LoaderName IS NOT NULL AND @LoaderId IS NOT NULL)
        THROW 51001, N'core.usp_RequestLoaderRun: pass exactly one of @LoaderName or @LoaderId.', 1;

    IF @LoaderName IS NOT NULL
        SELECT @Id = li.Id, @Name = li.Name
          FROM core.LoaderInfo AS li
         WHERE li.Name COLLATE Latin1_General_BIN2 = @LoaderName COLLATE Latin1_General_BIN2
           -- '=' ignores trailing spaces even in BIN2; the length check does not.
           AND DATALENGTH(li.Name) = DATALENGTH(CAST(@LoaderName AS VARCHAR(150)));
    ELSE
        SELECT @Id = li.Id, @Name = li.Name FROM core.LoaderInfo AS li WHERE li.Id = @LoaderId;

    IF @Id IS NULL
    BEGIN
        SET @Msg = CONCAT(N'core.usp_RequestLoaderRun: unknown loader ''',
                          COALESCE(@LoaderName, CAST(@LoaderId AS NVARCHAR(20))), N'''.');
        THROW 51002, @Msg, 1;
    END

    SELECT @HasSchedule = 1, @IsEnabled = s.IsEnabled
      FROM core.LoaderSchedule AS s
     WHERE s.LoaderId = @Id;

    IF @HasSchedule = 0
    BEGIN
        SET @Msg = CONCAT(N'core.usp_RequestLoaderRun: loader ''', @Name,
                          N''' has no core.LoaderSchedule row, so it cannot be run on demand.');
        THROW 51003, @Msg, 1;
    END

    IF @IsEnabled = 0
    BEGIN
        SET @Msg = CONCAT(N'core.usp_RequestLoaderRun: loader ''', @Name,
                          N''' is disabled in core.LoaderSchedule (IsEnabled = 0).');
        THROW 51004, @Msg, 1;
    END

    SET @ProposalId = COALESCE(@ProposalId, TRY_CAST(SESSION_CONTEXT(N'DbaAgent.ProposalId') AS BIGINT));

    BEGIN TRY
        INSERT core.LoaderRunRequest (LoaderId, RunRequestTypeId, RunRequestStatusId, Reason, RequestedBy, ProposalId)
        VALUES (@Id, 3, 1, @Reason, SUSER_SNAME(), @ProposalId);
        SET @NewId = SCOPE_IDENTITY();
    END TRY
    BEGIN CATCH
        IF ERROR_NUMBER() IN (2601, 2627)
        BEGIN
            SELECT @Existing = r.RequestId
              FROM core.LoaderRunRequest AS r
             WHERE r.LoaderId = @Id AND r.RunRequestStatusId = 1;
            SET @Msg = CONCAT(N'core.usp_RequestLoaderRun: loader ''', @Name,
                              N''' already has a queued request (RequestId ', @Existing,
                              N'). The dispatcher starts it within 5 minutes.');
            THROW 51005, @Msg, 1;
        END;
        THROW;
    END CATCH

    SELECT r.RequestId, li.Name AS LoaderName, t.Code AS RequestType, st.Code AS Status,
           r.Reason, r.RequestedBy, r.RequestedAt, r.ProposalId
      FROM core.LoaderRunRequest AS r
      JOIN core.LoaderInfo       AS li ON li.Id = r.LoaderId
      JOIN core.RunRequestType   AS t  ON t.RunRequestTypeId = r.RunRequestTypeId
      JOIN core.RunRequestStatus AS st ON st.RunRequestStatusId = r.RunRequestStatusId
     WHERE r.RequestId = @NewId;
END
GO

-- ----------------------------------------------------------------------------
-- core.usp_DispatcherBeginPass -- after the caller holds DataLoader:Dispatcher.
-- ----------------------------------------------------------------------------
CREATE OR ALTER PROCEDURE core.usp_DispatcherBeginPass
    @HostName   NVARCHAR(128),
    @AppVersion VARCHAR(50) = NULL,
    @PassId     BIGINT      OUTPUT
AS
BEGIN
    SET NOCOUNT ON;
    INSERT core.DispatcherPass (StartedAt, HostName, AppVersion)
    VALUES (SYSDATETIMEOFFSET() AT TIME ZONE 'Central Standard Time', @HostName, @AppVersion);
    SET @PassId = SCOPE_IDENTITY();
END
GO

-- ----------------------------------------------------------------------------
-- core.usp_DispatcherGetSchedules -- two result sets:
--   1. every ENABLED schedule row, with the latest handled slot and any Queued request
--   2. the cron lines of enabled Dispatcher-source (2) loaders
-- ----------------------------------------------------------------------------
CREATE OR ALTER PROCEDURE core.usp_DispatcherGetSchedules
AS
BEGIN
    SET NOCOUNT ON;

    SELECT s.LoaderId, li.Name AS LoaderName, s.ScheduleSourceId, s.TaskName, s.CatchUpMinutes,
           s.ScheduleSourceChangedAt,
           (SELECT MAX(r.DueAt) FROM core.LoaderRunRequest AS r
             WHERE r.LoaderId = s.LoaderId AND r.DueAt IS NOT NULL)        AS LastDueAt,
           (SELECT TOP (1) r.RequestId FROM core.LoaderRunRequest AS r
             WHERE r.LoaderId = s.LoaderId AND r.RunRequestStatusId = 1)    AS QueuedRequestId
      FROM core.LoaderSchedule AS s
      JOIN core.LoaderInfo     AS li ON li.Id = s.LoaderId
     WHERE s.IsEnabled = 1
     ORDER BY li.Name;

    SELECT c.LoaderScheduleCronId, c.LoaderId, c.CronExpression
      FROM core.LoaderScheduleCron AS c
      JOIN core.LoaderSchedule     AS s ON s.LoaderId = c.LoaderId
     WHERE s.IsEnabled = 1 AND s.ScheduleSourceId = 2
     ORDER BY c.LoaderId, c.LoaderScheduleCronId;
END
GO

-- ----------------------------------------------------------------------------
-- core.usp_DispatcherRecordSlot -- record one cron slot for one loader.
-- @Outcome: 'Queued' | 'Skipped' | 'AlreadyHandled'.
--   * a slot at or before the latest one already recorded -> AlreadyHandled
--     (also on a duplicate-key race: the unique slot index is the backstop)
--   * @Skip = 1 (missed outside the grace window) -> Skipped with @Detail
--   * the loader already has a Queued request -> Skipped "covered by request <id>"
--   * otherwise -> Queued
--   51010 @RunRequestTypeId is not 1 or 2
-- ----------------------------------------------------------------------------
CREATE OR ALTER PROCEDURE core.usp_DispatcherRecordSlot
    @LoaderId         INT,
    @DueAt            DATETIMEOFFSET(0),
    @RunRequestTypeId TINYINT,
    @Skip             BIT            = 0,
    @Detail           NVARCHAR(2000) = NULL,
    @RequestId        BIGINT         = NULL OUTPUT,
    @Outcome          VARCHAR(20)    = NULL OUTPUT
AS
BEGIN
    SET NOCOUNT ON;

    IF @RunRequestTypeId NOT IN (1, 2)
        THROW 51010, N'core.usp_DispatcherRecordSlot: @RunRequestTypeId must be 1 (Scheduled) or 2 (CatchUp).', 1;

    DECLARE @Now DATETIMEOFFSET(0) = SYSDATETIMEOFFSET() AT TIME ZONE 'Central Standard Time',
            @Queued BIGINT, @Status TINYINT, @Text NVARCHAR(2000), @Attempt INT = 0;

    SELECT @RequestId = NULL, @Outcome = NULL;

    WHILE @Attempt < 2
    BEGIN
        SET @Attempt += 1;

        IF EXISTS (SELECT 1 FROM core.LoaderRunRequest
                    WHERE LoaderId = @LoaderId AND DueAt IS NOT NULL AND DueAt >= @DueAt)
        BEGIN
            SET @Outcome = 'AlreadyHandled';
            RETURN;
        END

        SET @Queued = NULL;
        SELECT @Queued = RequestId FROM core.LoaderRunRequest
         WHERE LoaderId = @LoaderId AND RunRequestStatusId = 1;

        IF @Skip = 1
            SELECT @Status = 3, @Text = @Detail;
        ELSE IF @Queued IS NOT NULL
            SELECT @Status = 3,
                   @Text = LEFT(CONCAT(N'covered by request ', @Queued,
                                       CASE WHEN @Detail IS NULL THEN N'' ELSE N'; ' + @Detail END), 2000);
        ELSE
            SELECT @Status = 1, @Text = @Detail;

        BEGIN TRY
            INSERT core.LoaderRunRequest
                (LoaderId, RunRequestTypeId, RunRequestStatusId, DueAt, RequestedBy, StartedAt, Detail)
            VALUES
                (@LoaderId, @RunRequestTypeId, @Status, @DueAt, N'Dispatcher',
                 CASE WHEN @Status = 3 THEN @Now END, @Text);

            SET @RequestId = SCOPE_IDENTITY();
            SET @Outcome = CASE @Status WHEN 1 THEN 'Queued' ELSE 'Skipped' END;
            RETURN;
        END TRY
        BEGIN CATCH
            -- Duplicate slot: someone recorded it first -> loop and report AlreadyHandled.
            -- A Queued request appeared between the read and the insert -> loop and
            -- record the slot as covered. Anything else is a real error.
            IF ERROR_NUMBER() NOT IN (2601, 2627) THROW;
        END CATCH
    END;

    SET @Outcome = 'AlreadyHandled';
END
GO

-- ----------------------------------------------------------------------------
-- core.usp_DispatcherGetQueued -- oldest first, at most @MaxRows.
-- ----------------------------------------------------------------------------
CREATE OR ALTER PROCEDURE core.usp_DispatcherGetQueued
    @MaxRows INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT TOP (@MaxRows)
           r.RequestId, r.LoaderId, li.Name AS LoaderName, r.RunRequestTypeId, r.DueAt, r.RequestedAt,
           s.ScheduleSourceId, s.TaskName, s.IsEnabled
      FROM core.LoaderRunRequest AS r
      JOIN core.LoaderInfo       AS li ON li.Id = r.LoaderId
      LEFT JOIN core.LoaderSchedule AS s ON s.LoaderId = r.LoaderId
     WHERE r.RunRequestStatusId = 1
     ORDER BY r.RequestedAt, r.RequestId;
END
GO

-- ----------------------------------------------------------------------------
-- core.usp_DispatcherCompleteRequest -- Queued -> Started | Skipped | Failed.
--   51011 @RunRequestStatusId is not 2, 3 or 4
--   51012 the request is not Queued (already completed, or no such id)
-- ----------------------------------------------------------------------------
CREATE OR ALTER PROCEDURE core.usp_DispatcherCompleteRequest
    @RequestId          BIGINT,
    @RunRequestStatusId TINYINT,
    @Detail             NVARCHAR(2000)    = NULL,
    @ProcessId          INT               = NULL,
    @ProcessStartedAt   DATETIMEOFFSET(3) = NULL
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @Msg NVARCHAR(2048);

    IF @RunRequestStatusId NOT IN (2, 3, 4)
        THROW 51011, N'core.usp_DispatcherCompleteRequest: @RunRequestStatusId must be 2 (Started), 3 (Skipped) or 4 (Failed).', 1;

    UPDATE core.LoaderRunRequest
       SET RunRequestStatusId = @RunRequestStatusId,
           StartedAt          = SYSDATETIMEOFFSET() AT TIME ZONE 'Central Standard Time',
           Detail             = LEFT(@Detail, 2000),
           ProcessId          = @ProcessId,
           ProcessStartedAt   = @ProcessStartedAt
     WHERE RequestId = @RequestId
       AND RunRequestStatusId = 1;

    IF @@ROWCOUNT = 0
    BEGIN
        SET @Msg = CONCAT(N'core.usp_DispatcherCompleteRequest: request ', @RequestId, N' is not Queued.');
        THROW 51012, @Msg, 1;
    END
END
GO

-- ----------------------------------------------------------------------------
-- core.usp_DispatcherGetLaunched -- processes the dispatcher started that it has
-- not killed, started within @LookbackHours. Input to the run-deadline kill.
-- ----------------------------------------------------------------------------
CREATE OR ALTER PROCEDURE core.usp_DispatcherGetLaunched
    @LookbackHours INT = 48
AS
BEGIN
    SET NOCOUNT ON;
    SELECT r.RequestId, li.Name AS LoaderName, r.ProcessId, r.ProcessStartedAt, r.StartedAt
      FROM core.LoaderRunRequest AS r
      JOIN core.LoaderInfo       AS li ON li.Id = r.LoaderId
     WHERE r.RunRequestStatusId = 2
       AND r.ProcessId IS NOT NULL
       AND r.KilledAt IS NULL
       AND r.StartedAt >= DATEADD(HOUR, -@LookbackHours, SYSDATETIMEOFFSET());
END
GO

-- ----------------------------------------------------------------------------
-- core.usp_DispatcherMarkKilled
-- ----------------------------------------------------------------------------
CREATE OR ALTER PROCEDURE core.usp_DispatcherMarkKilled
    @RequestId BIGINT,
    @Detail    NVARCHAR(1000)
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE core.LoaderRunRequest
       SET KilledAt = SYSDATETIMEOFFSET() AT TIME ZONE 'Central Standard Time',
           Detail   = LEFT(CONCAT(Detail, CASE WHEN Detail IS NULL THEN N'' ELSE N' | ' END, @Detail), 2000)
     WHERE RequestId = @RequestId
       AND KilledAt IS NULL;
END
GO

-- ----------------------------------------------------------------------------
-- core.usp_DispatcherCompletePass -- totals, then purge old passes (bounded).
-- ----------------------------------------------------------------------------
CREATE OR ALTER PROCEDURE core.usp_DispatcherCompletePass
    @PassId          BIGINT,
    @RequestsCreated INT,
    @Started         INT,
    @Skipped         INT,
    @Failed          INT,
    @Killed          INT,
    @ErrorText       NVARCHAR(2000) = NULL,
    @RetentionDays   INT            = 30
AS
BEGIN
    SET NOCOUNT ON;

    UPDATE core.DispatcherPass
       SET CompletedAt     = SYSDATETIMEOFFSET() AT TIME ZONE 'Central Standard Time',
           RequestsCreated = @RequestsCreated,
           Started         = @Started,
           Skipped         = @Skipped,
           Failed          = @Failed,
           Killed          = @Killed,
           ErrorText       = LEFT(@ErrorText, 2000)
     WHERE PassId = @PassId;

    DELETE TOP (1000) FROM core.DispatcherPass
     WHERE StartedAt < DATEADD(DAY, -@RetentionDays, SYSDATETIMEOFFSET())
       AND PassId <> @PassId;
END
GO
```

- [ ] **Step 2: Parse-check**

Run: `.\scripts\Test-SqlParses.ps1 -Path sql\Core`
Expected: exit 0 with `010_CreateLoaderDispatcher.sql` listed.

- [ ] **Step 3: Commit**

```bash
git add sql/Core/010_CreateLoaderDispatcher.sql
git commit -m "Add loader dispatcher tables and procedures (sql/Core/010)"
```

---

### Task 5: Rollback-only behaviour tests for 010

**Files:**
- Create: `sql/Core/tests/010_LoaderDispatcher.Tests.sql`

- [ ] **Step 1: Write the test script**

Create `sql/Core/tests/010_LoaderDispatcher.Tests.sql`:

```sql
-- =============================================================================
-- 010_LoaderDispatcher.Tests.sql
-- Behaviour tests for sql/Core/010 (dispatcher tables, trigger and procs).
--
-- 🔒 ROLLBACK-ONLY, and still a WRITE: run on a DEV/test copy of
-- DataLoaderPlatform with 009 and 010 deployed, never on ARMH-OPSDB01 unless
-- specifically asked. One transaction, always rolled back. IDENTITY values
-- consumed inside it are not given back (gaps on DEV are expected).
--
-- XACT_ABORT is OFF on purpose: the procs under test raise errors that must be
-- caught and checked without dooming the transaction.
--
-- Output: 'PASS <n>' per scenario, then 'ALL DISPATCHER SQL TESTS PASSED'.
-- A failure THROWs 51900+<n> naming the scenario.
-- =============================================================================

USE DataLoaderPlatform;
GO

SET NOCOUNT ON;
SET XACT_ABORT OFF;
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;

BEGIN TRY
    BEGIN TRANSACTION;

    DECLARE @A INT, @B INT, @C INT, @D INT, @Err INT, @N INT, @Id BIGINT, @Out VARCHAR(20),
            @Old DATETIMEOFFSET(0) = '2000-01-01T00:00:00-06:00',
            @T   DATETIMEOFFSET(0) = '2026-11-02T06:00:00-06:00';

    INSERT core.LoaderInfo (Name) VALUES ('zzDispA'); SET @A = SCOPE_IDENTITY();   -- source 1, enabled
    INSERT core.LoaderInfo (Name) VALUES ('zzDispB'); SET @B = SCOPE_IDENTITY();   -- source 2, enabled
    INSERT core.LoaderInfo (Name) VALUES ('zzDispC'); SET @C = SCOPE_IDENTITY();   -- no schedule row
    INSERT core.LoaderInfo (Name) VALUES ('zzDispD'); SET @D = SCOPE_IDENTITY();   -- disabled

    INSERT core.LoaderSchedule (LoaderId, ScheduleSourceId, TaskName) VALUES (@A, 1, N'\DLP\zz Disp-A_1');
    INSERT core.LoaderSchedule (LoaderId, ScheduleSourceId, TaskName) VALUES (@B, 2, NULL);
    INSERT core.LoaderSchedule (LoaderId, ScheduleSourceId, TaskName, IsEnabled) VALUES (@D, 1, N'\DLP\zzDispD', 0);

    -- 1. On-demand request by exact name: one Queued OnDemand row, requested by this login.
    EXEC core.usp_RequestLoaderRun @LoaderName = N'zzDispA', @Reason = N'test 1';
    IF NOT EXISTS (SELECT 1 FROM core.LoaderRunRequest WHERE LoaderId = @A AND RunRequestTypeId = 3
                     AND RunRequestStatusId = 1 AND DueAt IS NULL AND RequestedBy = SUSER_SNAME() AND Reason = N'test 1')
        THROW 51901, '1: expected one Queued OnDemand request for zzDispA', 1;
    PRINT 'PASS 1';

    -- 2. A second request while one is Queued: 51005, and still exactly one Queued row.
    SET @Err = 0;
    BEGIN TRY EXEC core.usp_RequestLoaderRun @LoaderName = N'zzDispA'; END TRY BEGIN CATCH SET @Err = ERROR_NUMBER(); END CATCH
    SELECT @N = COUNT(*) FROM core.LoaderRunRequest WHERE LoaderId = @A AND RunRequestStatusId = 1;
    IF @Err <> 51005 OR @N <> 1 THROW 51902, '2: expected 51005 and one Queued row', 1;
    PRINT 'PASS 2';

    -- 3. Unknown name, wrong case and a trailing space are all unknown (51002).
    SET @Err = 0; BEGIN TRY EXEC core.usp_RequestLoaderRun @LoaderName = N'zzNoSuchLoader'; END TRY BEGIN CATCH SET @Err = ERROR_NUMBER(); END CATCH
    IF @Err <> 51002 THROW 51903, '3a: unknown name not refused with 51002', 1;
    SET @Err = 0; BEGIN TRY EXEC core.usp_RequestLoaderRun @LoaderName = N'zzdispb'; END TRY BEGIN CATCH SET @Err = ERROR_NUMBER(); END CATCH
    IF @Err <> 51002 THROW 51903, '3b: wrong-case name not refused with 51002', 1;
    SET @Err = 0; BEGIN TRY EXEC core.usp_RequestLoaderRun @LoaderName = N'zzDispB '; END TRY BEGIN CATCH SET @Err = ERROR_NUMBER(); END CATCH
    IF @Err <> 51002 THROW 51903, '3c: trailing-space name not refused with 51002', 1;
    PRINT 'PASS 3';

    -- 4. No schedule row (51003), disabled (51004), neither/both parameters (51001).
    SET @Err = 0; BEGIN TRY EXEC core.usp_RequestLoaderRun @LoaderName = N'zzDispC'; END TRY BEGIN CATCH SET @Err = ERROR_NUMBER(); END CATCH
    IF @Err <> 51003 THROW 51904, '4a: unscheduled loader not refused with 51003', 1;
    SET @Err = 0; BEGIN TRY EXEC core.usp_RequestLoaderRun @LoaderId = @D; END TRY BEGIN CATCH SET @Err = ERROR_NUMBER(); END CATCH
    IF @Err <> 51004 THROW 51904, '4b: disabled loader not refused with 51004', 1;
    SET @Err = 0; BEGIN TRY EXEC core.usp_RequestLoaderRun; END TRY BEGIN CATCH SET @Err = ERROR_NUMBER(); END CATCH
    IF @Err <> 51001 THROW 51904, '4c: no parameters not refused with 51001', 1;
    SET @Err = 0; BEGIN TRY EXEC core.usp_RequestLoaderRun @LoaderName = N'zzDispB', @LoaderId = @B; END TRY BEGIN CATCH SET @Err = ERROR_NUMBER(); END CATCH
    IF @Err <> 51001 THROW 51904, '4d: both parameters not refused with 51001', 1;
    PRINT 'PASS 4';

    -- 5. ProposalId from the parameter, else from SESSION_CONTEXT.
    EXEC core.usp_RequestLoaderRun @LoaderId = @B, @ProposalId = 777;
    IF NOT EXISTS (SELECT 1 FROM core.LoaderRunRequest WHERE LoaderId = @B AND RunRequestStatusId = 1 AND ProposalId = 777)
        THROW 51905, '5a: ProposalId parameter not stored', 1;
    UPDATE core.LoaderRunRequest SET RunRequestStatusId = 2 WHERE LoaderId = @B AND RunRequestStatusId = 1;
    EXEC sys.sp_set_session_context @key = N'DbaAgent.ProposalId', @value = 888;
    EXEC core.usp_RequestLoaderRun @LoaderId = @B;
    EXEC sys.sp_set_session_context @key = N'DbaAgent.ProposalId', @value = NULL;
    IF NOT EXISTS (SELECT 1 FROM core.LoaderRunRequest WHERE LoaderId = @B AND RunRequestStatusId = 1 AND ProposalId = 888)
        THROW 51905, '5b: ProposalId not taken from SESSION_CONTEXT', 1;
    UPDATE core.LoaderRunRequest SET RunRequestStatusId = 2 WHERE LoaderId = @B AND RunRequestStatusId = 1;
    PRINT 'PASS 5';

    -- 6. Trigger: ScheduleSourceChangedAt moves only when the source changes; ModifiedAt always.
    UPDATE core.LoaderSchedule SET ScheduleSourceChangedAt = @Old, ModifiedAt = @Old WHERE LoaderId = @A;
    UPDATE core.LoaderSchedule SET CatchUpMinutes = 60 WHERE LoaderId = @A;
    IF NOT EXISTS (SELECT 1 FROM core.LoaderSchedule WHERE LoaderId = @A AND ScheduleSourceChangedAt = @Old AND ModifiedAt > @Old)
        THROW 51906, '6a: non-source update moved ScheduleSourceChangedAt or left ModifiedAt', 1;
    UPDATE core.LoaderSchedule SET ScheduleSourceId = 2 WHERE LoaderId = @A;
    IF NOT EXISTS (SELECT 1 FROM core.LoaderSchedule WHERE LoaderId = @A AND ScheduleSourceChangedAt > @Old)
        THROW 51906, '6b: source change did not set ScheduleSourceChangedAt', 1;
    UPDATE core.LoaderSchedule SET ScheduleSourceId = 1 WHERE LoaderId = @A;
    PRINT 'PASS 6';

    -- 7. TaskName CHECKs: bad character, wrong-case prefix, prefix only, NULL on source 1.
    SET @Err = 0; BEGIN TRY UPDATE core.LoaderSchedule SET TaskName = N'\DLP\bad;name' WHERE LoaderId = @A; END TRY BEGIN CATCH SET @Err = ERROR_NUMBER(); END CATCH
    IF @Err <> 547 THROW 51907, '7a: TaskName with ; accepted', 1;
    SET @Err = 0; BEGIN TRY UPDATE core.LoaderSchedule SET TaskName = N'\dlp\zzDispA' WHERE LoaderId = @A; END TRY BEGIN CATCH SET @Err = ERROR_NUMBER(); END CATCH
    IF @Err <> 547 THROW 51907, '7b: lower-case \dlp\ prefix accepted', 1;
    SET @Err = 0; BEGIN TRY UPDATE core.LoaderSchedule SET TaskName = N'\DLP\' WHERE LoaderId = @A; END TRY BEGIN CATCH SET @Err = ERROR_NUMBER(); END CATCH
    IF @Err <> 547 THROW 51907, '7c: bare \DLP\ accepted', 1;
    SET @Err = 0; BEGIN TRY UPDATE core.LoaderSchedule SET TaskName = NULL WHERE LoaderId = @A; END TRY BEGIN CATCH SET @Err = ERROR_NUMBER(); END CATCH
    IF @Err <> 547 THROW 51907, '7d: NULL TaskName on source 1 accepted', 1;
    PRINT 'PASS 7';

    -- 8. RecordSlot: Queued; same slot again and an earlier slot -> AlreadyHandled.
    EXEC core.usp_DispatcherRecordSlot @LoaderId = @B, @DueAt = @T, @RunRequestTypeId = 1, @RequestId = @Id OUTPUT, @Outcome = @Out OUTPUT;
    IF @Out <> 'Queued' OR @Id IS NULL THROW 51908, '8a: on-time slot not Queued', 1;
    EXEC core.usp_DispatcherRecordSlot @LoaderId = @B, @DueAt = @T, @RunRequestTypeId = 1, @RequestId = @Id OUTPUT, @Outcome = @Out OUTPUT;
    IF @Out <> 'AlreadyHandled' THROW 51908, '8b: repeated slot not AlreadyHandled', 1;
    EXEC core.usp_DispatcherRecordSlot @LoaderId = @B, @DueAt = '2026-11-02T05:00:00-06:00', @RunRequestTypeId = 2, @RequestId = @Id OUTPUT, @Outcome = @Out OUTPUT;
    IF @Out <> 'AlreadyHandled' THROW 51908, '8c: earlier slot not AlreadyHandled', 1;
    PRINT 'PASS 8';

    -- 9. A later slot while a request is Queued -> Skipped "covered by request <id>".
    SELECT @Id = RequestId FROM core.LoaderRunRequest WHERE LoaderId = @B AND RunRequestStatusId = 1;
    EXEC core.usp_DispatcherRecordSlot @LoaderId = @B, @DueAt = '2026-11-02T06:30:00-06:00', @RunRequestTypeId = 1, @Outcome = @Out OUTPUT;
    IF @Out <> 'Skipped' OR NOT EXISTS (SELECT 1 FROM core.LoaderRunRequest WHERE LoaderId = @B
         AND DueAt = '2026-11-02T06:30:00-06:00' AND RunRequestStatusId = 3 AND StartedAt IS NOT NULL
         AND Detail LIKE CONCAT(N'covered by request ', @Id, N'%'))
        THROW 51909, '9: slot not Skipped as covered', 1;
    PRINT 'PASS 9';

    -- 10. CompleteRequest: Queued -> Started once; again -> 51012.
    EXEC core.usp_DispatcherCompleteRequest @RequestId = @Id, @RunRequestStatusId = 2, @Detail = N'pid 4242',
         @ProcessId = 4242, @ProcessStartedAt = '2026-11-02T06:00:05.123-06:00';
    IF NOT EXISTS (SELECT 1 FROM core.LoaderRunRequest WHERE RequestId = @Id AND RunRequestStatusId = 2
                     AND ProcessId = 4242 AND StartedAt IS NOT NULL)
        THROW 51910, '10a: request not Started', 1;
    SET @Err = 0; BEGIN TRY EXEC core.usp_DispatcherCompleteRequest @RequestId = @Id, @RunRequestStatusId = 4; END TRY BEGIN CATCH SET @Err = ERROR_NUMBER(); END CATCH
    IF @Err <> 51012 THROW 51910, '10b: completing a non-Queued request not refused with 51012', 1;
    PRINT 'PASS 10';

    -- 11. Launched list, then MarkKilled removes it from the list.
    IF NOT EXISTS (SELECT 1 FROM core.LoaderRunRequest WHERE RequestId = @Id AND KilledAt IS NULL)
        THROW 51911, '11a: setup', 1;
    EXEC core.usp_DispatcherMarkKilled @RequestId = @Id, @Detail = N'killed after 75 min';
    IF NOT EXISTS (SELECT 1 FROM core.LoaderRunRequest WHERE RequestId = @Id AND KilledAt IS NOT NULL
                     AND Detail = N'pid 4242 | killed after 75 min')
        THROW 51911, '11b: MarkKilled did not record the kill', 1;
    PRINT 'PASS 11';

    -- 12. DST fall-back: the two 01:30s are distinct slots.
    EXEC core.usp_DispatcherRecordSlot @LoaderId = @C, @DueAt = '2026-11-01T01:30:00-05:00', @RunRequestTypeId = 1, @Skip = 1, @Detail = N'test', @Outcome = @Out OUTPUT;
    IF @Out <> 'Skipped' THROW 51912, '12a: first 01:30 not recorded', 1;
    EXEC core.usp_DispatcherRecordSlot @LoaderId = @C, @DueAt = '2026-11-01T01:30:00-06:00', @RunRequestTypeId = 1, @Skip = 1, @Detail = N'test', @Outcome = @Out OUTPUT;
    IF @Out <> 'Skipped' THROW 51912, '12b: second 01:30 treated as the same slot', 1;
    PRINT 'PASS 12';

    -- 13. DueAt CHECK: an OnDemand row with a slot, and a Scheduled row without one, are refused.
    SET @Err = 0; BEGIN TRY INSERT core.LoaderRunRequest (LoaderId, RunRequestTypeId, DueAt) VALUES (@C, 3, @T); END TRY BEGIN CATCH SET @Err = ERROR_NUMBER(); END CATCH
    IF @Err <> 547 THROW 51913, '13a: OnDemand with DueAt accepted', 1;
    SET @Err = 0; BEGIN TRY INSERT core.LoaderRunRequest (LoaderId, RunRequestTypeId, RunRequestStatusId) VALUES (@C, 1, 3); END TRY BEGIN CATCH SET @Err = ERROR_NUMBER(); END CATCH
    IF @Err <> 547 THROW 51913, '13b: Scheduled without DueAt accepted', 1;
    PRINT 'PASS 13';

    -- 14. Pass bookkeeping.
    DECLARE @PassId BIGINT;
    EXEC core.usp_DispatcherBeginPass @HostName = N'zzHost', @AppVersion = 'zzTest', @PassId = @PassId OUTPUT;
    EXEC core.usp_DispatcherCompletePass @PassId = @PassId, @RequestsCreated = 3, @Started = 2, @Skipped = 1,
         @Failed = 0, @Killed = 1, @ErrorText = NULL;
    IF NOT EXISTS (SELECT 1 FROM core.DispatcherPass WHERE PassId = @PassId AND CompletedAt IS NOT NULL
                     AND RequestsCreated = 3 AND Started = 2 AND Skipped = 1 AND Killed = 1)
        THROW 51914, '14: pass not completed with its totals', 1;
    PRINT 'PASS 14';

    ROLLBACK TRANSACTION;
    PRINT 'ALL DISPATCHER SQL TESTS PASSED';
END TRY
BEGIN CATCH
    IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
    EXEC sys.sp_set_session_context @key = N'DbaAgent.ProposalId', @value = NULL;
    THROW;
END CATCH
GO
```

- [ ] **Step 2: Parse-check**

Run: `.\scripts\Test-SqlParses.ps1 -Path sql\Core`
Expected: exit 0 with the test script listed.

- [ ] **Step 3: Commit**

```bash
git add sql/Core/tests/010_LoaderDispatcher.Tests.sql
git commit -m "Add rollback-only behaviour tests for the dispatcher SQL"
```

---

### Task 6: Schedule seed (`011_SeedLoaderSchedules.sql`)

**Files:**
- Create: `sql/Core/011_SeedLoaderSchedules.sql`

- [ ] **Step 1: Write the seed**

Create `sql/Core/011_SeedLoaderSchedules.sql`:

```sql
-- =============================================================================
-- 011_SeedLoaderSchedules.sql
-- Schedule rows and cron lines for the 23 production loaders. INSERT-IF-MISSING:
-- an existing row or cron line is never changed, so re-running is a no-op and
-- edits made in the table after the first run survive.
--
-- Every row starts on ScheduleSourceId = 1 (TaskScheduler): the \DLP\ task keeps
-- running the loader and the cron lines are idle until the cutover
-- (scripts\Switch-LoadersToDispatcher.ps1). Cron lines are US Central WALL CLOCK
-- all year. Source: the \DLP\ task triggers read 2026-11-27 (spec Part A.12).
-- No rows for GridStatusIO, PJM or MISO (R&D / build-only).
--
-- 🔒 The owner reviews this before PROD. Requires 009 and 010.
-- =============================================================================

USE DataLoaderPlatform;
GO

SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @Seed TABLE (LoaderName VARCHAR(150) NOT NULL PRIMARY KEY, TaskName NVARCHAR(260) NOT NULL);
INSERT @Seed (LoaderName, TaskName) VALUES
    ('AGSI',              N'\DLP\AGSI'),
    ('Argus',             N'\DLP\Argus'),
    ('CME',               N'\DLP\CME'),
    ('Criterion',         N'\DLP\Criterion'),
    ('CWG',               N'\DLP\CWG'),
    ('EIA',               N'\DLP\EIA'),
    ('EnergyAspects',     N'\DLP\Energy Aspects'),
    ('EOX',               N'\DLP\EOX'),
    ('EvolutionMarkets',  N'\DLP\Evolution Markets'),
    ('Genscape',          N'\DLP\Genscape'),
    ('ICE',               N'\DLP\ICE'),
    ('IHSPointLogic',     N'\DLP\IHS PointLogic'),
    ('IIR',               N'\DLP\IIR'),
    ('Marex',             N'\DLP\Marex'),
    ('ModernCommodities', N'\DLP\Modern Commodities'),
    ('NGI',               N'\DLP\NGI'),
    ('NGX',               N'\DLP\NGX'),
    ('NUCORE',            N'\DLP\NUCORE'),
    ('OilX',              N'\DLP\OilX'),
    ('OPIS',              N'\DLP\OPIS'),
    ('Platts',            N'\DLP\Platts'),
    ('StormVista',        N'\DLP\Storm Vista'),
    ('Vulcan',            N'\DLP\Vulcan');

DECLARE @Cron TABLE (LoaderName VARCHAR(150) NOT NULL, CronExpression VARCHAR(100) NOT NULL,
                     PRIMARY KEY (LoaderName, CronExpression));
INSERT @Cron (LoaderName, CronExpression) VALUES
    ('AGSI',              '0 12 * * *'),
    ('AGSI',              '30 15 * * *'),
    ('Argus',             '5 16 * * 1-5'),
    ('Argus',             '30 19 * * 1-5'),
    ('CME',               '23 0 * * *'),
    ('Criterion',         '0 5-20 * * *'),
    ('CWG',               '10 5 * * 0-5'),
    ('CWG',               '0 7 * * 0-5'),
    ('CWG',               '1 12 * * 0-5'),
    ('EIA',               '30 22 * * *'),
    ('EnergyAspects',     '0 6 * * *'),
    ('EOX',               '10 10,12,14,16,20 * * 1-5'),
    ('EvolutionMarkets',  '0 14-23 * * *'),
    ('EvolutionMarkets',  '0 0-2 * * *'),
    ('Genscape',          '10 8 * * *'),
    ('ICE',               '3,33 15-19 * * 1-5'),
    ('ICE',               '3 20 * * 1-5'),
    ('ICE',               '30 21 * * 1-5'),
    ('IHSPointLogic',     '0 1-23/2 * * *'),
    ('IIR',               '0 18 * * *'),
    ('Marex',             '0 21 * * *'),
    ('ModernCommodities', '0 20 * * *'),
    ('NGI',               '15 19 * * *'),
    ('NGI',               '0 17 1-5 * *'),
    ('NGX',               '6 5 * * 1-5'),
    ('NGX',               '0 19 * * 1-5'),
    ('NUCORE',            '3 6 * * *'),
    ('OilX',              '10 5 * * *'),
    ('OPIS',              '5 17 * * 1-5'),
    ('OPIS',              '35 19 * * 1-5'),
    ('Platts',            '0 5,17,19,20 * * 1-5'),
    ('StormVista',        '10 6 * * *'),
    ('Vulcan',            '5 6 * * *');

-- Refuse to seed anything if a name is missing from core.LoaderInfo: a partial
-- seed would leave a loader with no schedule row and no error.
IF EXISTS (SELECT 1 FROM @Seed AS s WHERE NOT EXISTS (SELECT 1 FROM core.LoaderInfo AS li WHERE li.Name = s.LoaderName))
BEGIN
    SELECT s.LoaderName AS MissingFromLoaderInfo
      FROM @Seed AS s
     WHERE NOT EXISTS (SELECT 1 FROM core.LoaderInfo AS li WHERE li.Name = s.LoaderName);
    THROW 51090, N'011_SeedLoaderSchedules: loader name(s) missing from core.LoaderInfo (listed above). Nothing seeded.', 1;
END

BEGIN TRANSACTION;

INSERT core.LoaderSchedule (LoaderId, ScheduleSourceId, TaskName)
SELECT li.Id, 1, s.TaskName
  FROM @Seed AS s
  JOIN core.LoaderInfo AS li ON li.Name = s.LoaderName
 WHERE NOT EXISTS (SELECT 1 FROM core.LoaderSchedule AS x WHERE x.LoaderId = li.Id);
DECLARE @SchedulesAdded INT = @@ROWCOUNT;

INSERT core.LoaderScheduleCron (LoaderId, CronExpression)
SELECT li.Id, c.CronExpression
  FROM @Cron AS c
  JOIN core.LoaderInfo AS li ON li.Name = c.LoaderName
 WHERE NOT EXISTS (SELECT 1 FROM core.LoaderScheduleCron AS x
                    WHERE x.LoaderId = li.Id AND x.CronExpression = c.CronExpression);
DECLARE @CronAdded INT = @@ROWCOUNT;

COMMIT TRANSACTION;

SELECT @SchedulesAdded AS SchedulesAdded, @CronAdded AS CronLinesAdded;

SELECT li.Name AS LoaderName, ss.Code AS Source, s.TaskName, s.CatchUpMinutes, s.IsEnabled,
       STRING_AGG(c.CronExpression, ' | ') WITHIN GROUP (ORDER BY c.LoaderScheduleCronId) AS CronLines
  FROM core.LoaderSchedule AS s
  JOIN core.LoaderInfo     AS li ON li.Id = s.LoaderId
  JOIN core.ScheduleSource AS ss ON ss.ScheduleSourceId = s.ScheduleSourceId
  LEFT JOIN core.LoaderScheduleCron AS c ON c.LoaderId = s.LoaderId
 GROUP BY li.Name, ss.Code, s.TaskName, s.CatchUpMinutes, s.IsEnabled
 ORDER BY li.Name;
GO
```

- [ ] **Step 2: Parse-check**

Run: `.\scripts\Test-SqlParses.ps1 -Path sql\Core`
Expected: exit 0.

- [ ] **Step 3: Commit**

```bash
git add sql/Core/011_SeedLoaderSchedules.sql
git commit -m "Seed loader schedules and Central cron lines (sql/Core/011)"
```

---

### Task 7: Pin the SQL contract in C#

**Files:**
- Create: `tests/DataLoader.Core.Tests/DispatcherSqlContractTests.cs`

These pins protect what Plan 2's C# depends on: the lookup ids, and a seed that covers exactly the 23 production loaders with 5-field cron lines. (Cron validity itself is tested with Cronos in Plan 2.)

- [ ] **Step 1: Write the tests**

```csharp
using System.Text.RegularExpressions;
using Xunit;

namespace DataLoader.Core.Tests;

/// <summary>Pins sql/Core/010 and 011 against what the dispatcher code assumes.</summary>
public sealed class DispatcherSqlContractTests
{
    private static string RepoFile(params string[] parts) =>
        Path.Combine(new[] { AppContext.BaseDirectory, "..", "..", "..", "..", ".." }.Concat(parts).ToArray());

    private static string Sql(string file) => File.ReadAllText(RepoFile("sql", "Core", file));

    private static readonly string[] ProductionLoaders =
    {
        "AGSI", "Argus", "CME", "Criterion", "CWG", "EIA", "EnergyAspects", "EOX", "EvolutionMarkets",
        "Genscape", "ICE", "IHSPointLogic", "IIR", "Marex", "ModernCommodities", "NGI", "NGX", "NUCORE",
        "OilX", "OPIS", "Platts", "StormVista", "Vulcan"
    };

    [Theory]
    [InlineData("1, 'Scheduled'")]
    [InlineData("2, 'CatchUp'")]
    [InlineData("3, 'OnDemand'")]
    [InlineData("1, 'Queued'")]
    [InlineData("2, 'Started'")]
    [InlineData("3, 'Skipped'")]
    [InlineData("4, 'Failed'")]
    [InlineData("1, 'TaskScheduler'")]
    [InlineData("2, 'Dispatcher'")]
    public void Sql010_SeedsTheFixedLookupIds(string idAndCode) =>
        Assert.Contains("(" + idAndCode, Sql("010_CreateLoaderDispatcher.sql"));

    [Fact]
    public void Sql010_And011_StartWithUseDataLoaderPlatform()
    {
        foreach (var file in new[] { "010_CreateLoaderDispatcher.sql", "011_SeedLoaderSchedules.sql" })
        {
            var code = Regex.Replace(Sql(file), @"/\*.*?\*/|--[^\n]*", "", RegexOptions.Singleline).TrimStart();
            Assert.Matches(new Regex(@"^USE\s+DataLoaderPlatform\s*;\s*GO\b", RegexOptions.IgnoreCase), code);
        }
    }

    [Fact]
    public void Sql011_SeedsExactlyTheProductionLoaders_WithDlpTaskNames()
    {
        var rows = Regex.Matches(Sql("011_SeedLoaderSchedules.sql"), @"\('(?<n>\w+)',\s*N'(?<t>\\DLP\\[^']+)'\)");
        Assert.Equal(ProductionLoaders.OrderBy(x => x), rows.Select(m => m.Groups["n"].Value).OrderBy(x => x));
        Assert.All(rows, m => Assert.Matches(new Regex(@"^\\DLP\\[A-Za-z0-9 _-]+$"), m.Groups["t"].Value));
    }

    [Fact]
    public void Sql011_EveryLoaderHasAtLeastOneFiveFieldCronLine()
    {
        var lines = Regex.Matches(Sql("011_SeedLoaderSchedules.sql"), @"\('(?<n>\w+)',\s*'(?<c>[^']+)'\)")
            .Select(m => (Name: m.Groups["n"].Value, Cron: m.Groups["c"].Value)).ToList();

        Assert.Equal(ProductionLoaders.OrderBy(x => x), lines.Select(l => l.Name).Distinct().OrderBy(x => x));
        Assert.All(lines, l => Assert.Equal(5, l.Cron.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length));
    }
}
```

- [ ] **Step 2: Run**

Run: `dotnet test tests/DataLoader.Core.Tests/DataLoader.Core.Tests.csproj -c Release --filter "FullyQualifiedName~DispatcherSqlContractTests"`
Expected: all PASS (the scripts from Tasks 4 and 6 already exist; a failure here means a script disagrees with the spec, so fix the script, not the test).

- [ ] **Step 3: Commit**

```bash
git add tests/DataLoader.Core.Tests/DispatcherSqlContractTests.cs
git commit -m "Pin dispatcher SQL lookup ids and schedule seed"
```

---

### Task 8: Full verification

- [ ] **Step 1: Parse-check all SQL**

Run: `.\scripts\Test-SqlParses.ps1`
Expected: every `.sql` in `sql/` parses; exit 0.

- [ ] **Step 2: Core tests**

Run: `dotnet test tests/DataLoader.Core.Tests/DataLoader.Core.Tests.csproj -c Release`
Expected: all PASS. (Only `sql/` and a test project changed, so per `scoped-test-policy` the Core test project is the scope; no `src/` change in this plan.)

- [ ] **Step 3: Build**

Run: `dotnet build DataLoaderPlatform.sln -c Release`
Expected: `0 Error(s)`.

---

### Task 9: Hand-over to the owner (no execution)

Write nothing to any server. Put this block in the PR description and in your report:

**DEV (owner, in SSMS, connected to the DEV copy of `DataLoaderPlatform`), in order:**
1. `sql/Core/007_CreateWatchdogFindings.sql` (widens the signal list; re-issues the proc)
2. `sql/Core/008_WatchdogDataVolume.sql`
3. `sql/Core/009_CaptureProdBaseline.sql`
4. `sql/Core/005_CreateAdditionalProcesses.sql` (now harmless; confirms the guard)
5. `sql/Core/010_CreateLoaderDispatcher.sql`
6. `sql/Core/tests/010_LoaderDispatcher.Tests.sql` → expect `ALL DISPATCHER SQL TESTS PASSED`
7. `sql/Core/tests/007_WatchdogFindings.Tests.sql` → expect `ALL WATCHDOG PROC TESTS PASSED`
8. `sql/Core/011_SeedLoaderSchedules.sql` → expect 23 rows in the final result, all `TaskScheduler`

**PROD (owner, `ARMH-OPSDB01`, after DEV passes)** — revised after the final review (2026-11-27):
1. `007`, with `SET LOCK_TIMEOUT 10000;` at the top of the window, **not** in the minutes around the hourly `\DLP\Watchdog` pass. On prod it drops and re-adds `CK_WatchdogFinding_Signal` (one transaction, a brief schema lock on `core.WatchdogFinding` that blocks DBAgent reads for seconds) and re-issues `usp_RecordWatchdogPass` (one extra `CASE` branch) and its grants. All four `core.WatchdogFinding` indexes already exist on prod (checked read-only 2026-11-27), so none is created.
2. `008`: re-issues the identical proc and one grant. Optional on prod after step 1; harmless.
3. **Skip `009` on prod.** Its only effect there would be re-issuing `usp_RunAdditionalProcesses` with the body prod already has (identical text; `uses_ansi_nulls`/`uses_quoted_identifier` both 1, checked 2026-11-27). It exists for DEV and fresh databases.
4. `010`: new tables, procedures, trigger and indexes only. Creating its foreign keys briefly locks `core.LoaderInfo`.
5. `011`: expect 23 schedules and 33 cron lines, all `TaskScheduler`, so nothing runs differently until the cutover.

Not the test scripts. DbaAgent must not switch `RERUN_LOADER` to `core.usp_RequestLoaderRun` until `\DLP\Dispatcher` exists: until then a request just sits Queued and blocks the next one for that loader.

**Rollback (PROD):** drop the 010 objects in this order — procs, trigger, `core.DispatcherPass`, `core.LoaderRunRequest`, `core.LoaderScheduleCron`, `core.LoaderSchedule`, the three lookups. Dropping `usp_RequestLoaderRun` also removes DbaAgent's EXECUTE grant on it. 007's widened constraint can stay (it only allows more codes).
