<#
.SYNOPSIS
    Moves loaders from their \DLP\ Task Scheduler triggers to the loader dispatcher
    (flip-then-disable), or back again (enable-then-unflip). Owner-run only.

.DESCRIPTION
    Standalone -- needs nothing but Windows PowerShell 5.1 (no &&/||, no ternary, no
    null-coalescing), System.Data.SqlClient and schtasks.exe. Follows the comment-based
    help / Write-Ok / Write-Warn2 / Fail / -SelfTest style of Rotate-Logs.ps1 and
    Release.ps1. Plan: docs/superpowers/plans/2026-11-27-loader-dispatcher-05-cutover.md,
    Task 3. Spec: A.3 (flip-then-disable), B section 6 (cutover).

    A loader is on Task Scheduler while core.LoaderSchedule.ScheduleSourceId = 1, and on
    the dispatcher's cron while it is 2. Moving one takes two writes, in an order that
    prefers a possible double start (the loader's SQL app lock makes the second start
    exit 0) to a missed slot:

      -Apply     1. UPDATE core.LoaderSchedule 1 -> 2   ("Flip")
                 2. schtasks /change /disable          ("Disable")
      -Rollback  1. schtasks /change /enable           ("Enable")
                 2. UPDATE core.LoaderSchedule 2 -> 1   ("Unflip")

    The ONLY SQL this script writes is
        UPDATE core.LoaderSchedule SET ScheduleSourceId = @To WHERE LoaderId = @LoaderId AND ScheduleSourceId = @From;
    LoaderId is never in a SET list: trg_LoaderSchedule_Audit refuses that (51013).
    Each UPDATE must affect exactly one row, or the run stops ("changed elsewhere?").

    Held back: held back loaders stay where they are (on their current source) and are
    listed with the reason. -Apply holds back a loader whose schedule row has IsEnabled = 0, whose
    task is missing, has more than one action, has a non-command action, or does not run
    %DataLoaderPlatform%\<Loader>.cmd, and a source-1 loader whose task is disabled today
    (paused). A redirect after the .cmd (\DLP\Storm Vista) is eligible and is reported as
    a note. -Rollback always plans the Enable for a source-2 loader whose task exists
    (idempotent; the read-back after each schtasks step verifies it), and holds back a
    source-2 loader whose task is missing (unflipping it would leave nothing to start
    it). \DLP\Watchdog and \DLP\Dispatcher are never touched, even if a schedule row
    names one.

    Idempotent: re-running -Apply skips loaders already on source 2 with their task
    disabled or missing, and a loader on source 2 whose task is still enabled only gets
    the disable. On the first failed step the run stops, prints every step done so far
    and the failed one, names every loader in the plan whose END state has BOTH the
    dispatcher and its task able to start it, prints "State now", and exits 1. A SQL step
    that throws (rather than affecting 0 rows) is reported as outcome unknown.

    Any task read problem stops the whole run; -Rollback -Loader <X> is the per-loader workaround.

    schtasks /change /disable on a password-logon task is expected to work without the
    password; the OPIS canary proves it, and the fallback is Disable-ScheduledTask
    -CimSession.

    -Apply refuses to run unless \DLP\Dispatcher exists and is enabled AND
    core.DispatcherPass has a pass completed in the last 15 minutes. -Apply and
    -Rollback print the plan and ask for the word APPLY / ROLLBACK to be typed.
    -Force skips both (loudly).

    Exit codes: 0 success (including "nothing to do" and every -DryRun), 1 anything else.

.PARAMETER DryRun
    The default when neither -Apply nor -Rollback is given. Reads core.LoaderSchedule
    (SELECT) and the tasks (schtasks /query) and prints the Apply plan. Writes nothing.
    Cannot be combined with -Apply or -Rollback; to preview a rollback, read the plan
    -Rollback prints before its confirmation prompt and answer anything but ROLLBACK.

.PARAMETER Apply
    Flip then disable every eligible loader (or just -Loader).

.PARAMETER Rollback
    Enable then unflip every loader on the dispatcher (or just -Loader).

.PARAMETER Loader
    Limit to one loader, by core.LoaderInfo.Name (case-insensitive). An unknown name fails.

.PARAMETER SqlServer
    Server holding the DataLoaderPlatform database. Default ARMH-OPSDB01.

.PARAMETER Database
    Default DataLoaderPlatform.

.PARAMETER TaskHost
    The schtasks /s target. Default ARMH-OPSDB01.

.PARAMETER Force
    Skip the typed confirmation and the -Apply preflight (problems are still printed).

.PARAMETER SelfTest
    Run the built-in self-test instead: swaps the three outside-world seams
    ($script:InvokeSqlQuery, $script:InvokeSqlNonQuery, $script:InvokeSchtasks) and the
    confirmation prompt for in-memory recording fakes, calls the SAME functions a real
    run uses, prints one PASS/FAIL line per case and exits non-zero if any failed.
    Ignores every other parameter and never touches a server.

.EXAMPLE
    .\scripts\Switch-LoadersToDispatcher.ps1 -DryRun
    Show the Apply plan for every loader. Read-only.

.EXAMPLE
    .\scripts\Switch-LoadersToDispatcher.ps1 -Apply -Loader OPIS
    The canary: move OPIS only.

.EXAMPLE
    .\scripts\Switch-LoadersToDispatcher.ps1 -Rollback
    Put every loader back on Task Scheduler.

.EXAMPLE
    .\scripts\Switch-LoadersToDispatcher.ps1 -SelfTest
    Run the self-test suite against fakes.
#>
[CmdletBinding()]
param(
    [switch] $DryRun,                       # the default when neither -Apply nor -Rollback is given
    [switch] $Apply,
    [switch] $Rollback,
    [string] $Loader,                       # limit to one loader (core.LoaderInfo.Name)
    [string] $SqlServer = 'ARMH-OPSDB01',
    [string] $Database  = 'DataLoaderPlatform',
    [string] $TaskHost  = 'ARMH-OPSDB01',   # schtasks /s target
    [switch] $Force,                        # skip the typed confirmation and the Apply preflight
    [switch] $SelfTest
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

function Write-Step  ([string]$m) { Write-Host ''; Write-Host "==> $m" -ForegroundColor Cyan }
function Write-Ok    ([string]$m) { Write-Host "    $m" -ForegroundColor Green }
function Write-Info  ([string]$m) { Write-Host "    $m" -ForegroundColor DarkGray }
function Write-Warn2 ([string]$m) { Write-Host "    $m" -ForegroundColor Yellow }
function Fail        ([string]$m) { Write-Host ''; Write-Host "FAILED: $m" -ForegroundColor Red; exit 1 }

# The only SQL this script ever writes. LoaderId is in the WHERE, never in the SET (51013).
$script:FlipSql = 'UPDATE core.LoaderSchedule SET ScheduleSourceId = @To WHERE LoaderId = @LoaderId AND ScheduleSourceId = @From;'

$script:ScheduleSql = 'SELECT li.Name AS LoaderName, s.LoaderId, s.ScheduleSourceId, s.TaskName, s.IsEnabled FROM core.LoaderSchedule AS s JOIN core.LoaderInfo AS li ON li.Id = s.LoaderId ORDER BY li.Name;'

# Re-read right before a Disable-only step: the plan was read before the confirmation prompt.
$script:SourceSql = 'SELECT ScheduleSourceId FROM core.LoaderSchedule WHERE LoaderId = @LoaderId;'

$script:RecentPassSql ='SELECT CASE WHEN MAX(CompletedAt) >= DATEADD(MINUTE, -15, SYSDATETIMEOFFSET()) THEN 1 ELSE 0 END AS Recent FROM core.DispatcherPass;'

# Platform tasks with no schedule row of their own; no step may ever target them.
$script:ReservedTaskNames = @('\DLP\Watchdog', '\DLP\Dispatcher')

# =========================================================================================
# Seams: the only places that touch the outside world. -SelfTest swaps these script-scope
# scriptblocks for in-memory fakes. A seam returning rows returns them with a leading
# comma, so assign its result (never wrap the call in @()) and then @() the variable.
# =========================================================================================
$script:InvokeSqlQuery = {   # returns an array of PSCustomObject rows
    param([string] $Sql, [hashtable] $Parameters)
    $cs = "Server=$SqlServer;Database=$Database;Integrated Security=SSPI;Connect Timeout=15;Application Name=Switch-LoadersToDispatcher"
    $conn = New-Object System.Data.SqlClient.SqlConnection $cs
    try {
        $conn.Open()
        $cmd = $conn.CreateCommand(); $cmd.CommandText = $Sql; $cmd.CommandTimeout = 30
        foreach ($k in $Parameters.Keys) { [void]$cmd.Parameters.AddWithValue($k, $Parameters[$k]) }
        $reader = $cmd.ExecuteReader()
        $rows = New-Object System.Collections.Generic.List[object]
        while ($reader.Read()) {
            $row = [ordered]@{}
            for ($i = 0; $i -lt $reader.FieldCount; $i++) { $row[$reader.GetName($i)] = $(if ($reader.IsDBNull($i)) { $null } else { $reader.GetValue($i) }) }
            $rows.Add([pscustomobject]$row)
        }
        return ,$rows.ToArray()
    } finally { $conn.Dispose() }
}
$script:InvokeSqlNonQuery = {   # returns rows affected
    param([string] $Sql, [hashtable] $Parameters)
    $cs = "Server=$SqlServer;Database=$Database;Integrated Security=SSPI;Connect Timeout=15;Application Name=Switch-LoadersToDispatcher"
    $conn = New-Object System.Data.SqlClient.SqlConnection $cs
    try {
        $conn.Open()
        # NO explicit transaction (spec A.14): one autocommitted UPDATE per step.
        $cmd = $conn.CreateCommand(); $cmd.CommandText = $Sql; $cmd.CommandTimeout = 30
        foreach ($k in $Parameters.Keys) { [void]$cmd.Parameters.AddWithValue($k, $Parameters[$k]) }
        return [int]$cmd.ExecuteNonQuery()
    } finally { $conn.Dispose() }
}
$script:InvokeSchtasks = {      # returns @{ ExitCode = <int>; Output = <string> }
    param([string[]] $Arguments)
    # Windows PowerShell 5.1 turns a native command's redirected stderr into a terminating
    # error under 'Stop'; schtasks reports "not found" on stderr, which is an answer here.
    $ErrorActionPreference = 'Continue'
    # Join the lines ourselves: Out-String would wrap long XML lines at the console width.
    $lines = @(& schtasks.exe @Arguments 2>&1 | ForEach-Object { "$_" })
    $code = $LASTEXITCODE
    @{ ExitCode = $code; Output = ($lines -join "`r`n") }
}
$script:ReadConfirmation = {    # returns what the operator typed
    param([string] $Prompt)
    Read-Host -Prompt $Prompt
}

# =========================================================================================
# Functions
# =========================================================================================
# 1. Schedule rows (read-only). -Loader filters case-insensitively; an unknown name throws.
function Get-LoaderScheduleRows {
    param([string] $LoaderFilter)
    $result = & $script:InvokeSqlQuery $script:ScheduleSql @{}
    $rows = @($result)
    if ($LoaderFilter) {
        $rows = @($rows | Where-Object { $_.LoaderName -ieq $LoaderFilter })
        if ($rows.Count -eq 0) { throw "Unknown loader '$LoaderFilter': no core.LoaderSchedule row for that core.LoaderInfo.Name." }
    }
    $rows
}

# 2. One task's state via schtasks /query /xml (read-only).
#    @{ Exists; Enabled; Actions = @("<Command> <Arguments>", ...) }
#    "Not found" is an answer (Exists = $false). Any OTHER schtasks failure (access denied,
#    host unreachable) throws: reading it as "not found" would hold every loader back, and
#    in -Rollback would unflip a loader without re-enabling its task.
function Get-TaskState {
    param([string] $TaskName)
    $missing = @{ Exists = $false; Enabled = $false; Actions = @() }
    if ([string]::IsNullOrWhiteSpace($TaskName)) { return $missing }
    $r = & $script:InvokeSchtasks @('/query', '/s', $TaskHost, '/tn', $TaskName, '/xml')
    $output = [string]$r.Output
    if ($r.ExitCode -ne 0) {
        # Assumes English schtasks messages ("The system cannot find the file specified.",
        # "The specified task name ... does not exist"), true on ARMH-OPSDB01. On another
        # locale "not found" would not match and the run would fail loudly, never guess.
        if ($output -match 'cannot find|does not exist') { return $missing }
        throw ("schtasks /query for '{0}' failed (exit {1}): {2}" -f $TaskName, $r.ExitCode, $output.Trim())
    }
    $start = $output.IndexOf('<')
    if ($start -lt 0) { throw "schtasks /query for '$TaskName' returned no XML: $($output.Trim())" }
    $xml = New-Object System.Xml.XmlDocument
    $xml.LoadXml($output.Substring($start).Trim())
    $taskNs = 'http://schemas.microsoft.com/windows/2004/02/mit/task'
    $root = $xml.DocumentElement
    # Validate the root BEFORE any default applies: every XPath below would silently match
    # nothing on a foreign document, and "nothing" reads as enabled with no actions.
    if ($null -eq $root -or $root.LocalName -cne 'Task' -or $root.NamespaceURI -cne $taskNs) {   # XML names are case-sensitive
        $rootText = '(none)'; if ($null -ne $root) { $rootText = '<{0} xmlns="{1}">' -f $root.LocalName, $root.NamespaceURI }
        throw ("schtasks /query for '{0}' returned XML that is not a Task Scheduler <Task> (root {1}); refusing to guess its state" -f $TaskName, $rootText)
    }
    $ns = New-Object System.Xml.XmlNamespaceManager $xml.NameTable
    $ns.AddNamespace('t', $taskNs)

    # Task Scheduler's defaults: no <Settings>, or <Settings> without <Enabled>, is enabled.
    # xs:boolean allows true/false/1/0; anything else is not guessed at.
    $enabled = $true
    $settingsNode = $xml.SelectSingleNode('/t:Task/t:Settings', $ns)
    if ($null -ne $settingsNode) {
        $enabledNode = $settingsNode.SelectSingleNode('t:Enabled', $ns)
        if ($null -ne $enabledNode) {
            $text = $enabledNode.InnerText.Trim()
            if ($text -eq 'false' -or $text -eq '0') { $enabled = $false }
            elseif ($text -ne 'true' -and $text -ne '1') { throw "schtasks /query for '$TaskName': unrecognised <Enabled> value '$text'" }
        }
    }

    $actions = New-Object System.Collections.Generic.List[string]
    $actionsNode = $xml.SelectSingleNode('/t:Task/t:Actions', $ns)
    if ($null -ne $actionsNode) {
        foreach ($child in $actionsNode.ChildNodes) {
            if ($child.NodeType -ne [System.Xml.XmlNodeType]::Element) { continue }
            if ($child.LocalName -eq 'Exec') {
                $cmdNode = $child.SelectSingleNode('t:Command', $ns)
                $argNode = $child.SelectSingleNode('t:Arguments', $ns)
                $cmdText = ''; if ($null -ne $cmdNode) { $cmdText = $cmdNode.InnerText }
                $argText = ''; if ($null -ne $argNode) { $argText = $argNode.InnerText }
                $actions.Add(("{0} {1}" -f $cmdText, $argText).Trim())
            } else {
                $actions.Add("<$($child.LocalName) action>")   # ComHandler, SendEmail, ... still count
            }
        }
    }
    @{ Exists = $true; Enabled = $enabled; Actions = $actions.ToArray() }
}

function Get-LauncherPattern {
    param([string] $LoaderName)
    # "%DataLoaderPlatform%\<Loader>.cmd" not followed by another name character; IgnoreCase
    # at the call site. The dispatcher runs the launcher from the platform root, so a task
    # running some other <Loader>.cmd (D:\Other\OPIS.cmd) is not the same job.
    [regex]::Escape('%DataLoaderPlatform%\') + [regex]::Escape($LoaderName) + '\.cmd(?![A-Za-z0-9_])'
}

# 3. Why a loader's task cannot be moved (Apply), or $null when it can.
function Get-HoldBackReason {
    param([string] $LoaderName, [hashtable] $TaskState)
    if (-not $TaskState.Exists) { return 'task not found' }
    $actions = @($TaskState.Actions)
    if ($actions.Count -ne 1) { return ('{0} actions (only {1}.cmd can move)' -f $actions.Count, $LoaderName) }
    $action = [string]$actions[0]
    $launcher = '%DataLoaderPlatform%\{0}.cmd' -f $LoaderName
    $nonExec = [regex]::Match($action, '^<(?<kind>\w+) action>$')
    if ($nonExec.Success) {
        return ('action is a {0} action, not a command (only {1} can move)' -f $nonExec.Groups['kind'].Value, $launcher)
    }
    if (-not [regex]::IsMatch($action, (Get-LauncherPattern $LoaderName), 'IgnoreCase')) {
        return ('action does not run {0}: {1}' -f $launcher, $action)
    }
    return $null
}

#    Anything after "<Loader>.cmd" in an eligible action: the dispatcher runs <Loader>.cmd
#    alone, so a redirect (\DLP\Storm Vista) or extra argument is not reproduced.
function Get-ActionNote {
    param([string] $LoaderName, [hashtable] $TaskState)
    if (-not $TaskState.Exists) { return $null }
    $actions = @($TaskState.Actions)
    if ($actions.Count -ne 1) { return $null }
    $m = [regex]::Match([string]$actions[0], (Get-LauncherPattern $LoaderName) + '"?(?<rest>.*)$', 'IgnoreCase')
    if (-not $m.Success) { return $null }
    $rest = $m.Groups['rest'].Value.Trim()
    if ($rest -eq '') { return $null }
    if ($rest.Contains('>')) { return "action also redirects output ($rest); the dispatcher does not reproduce it" }
    return "action passes more after $LoaderName.cmd ($rest); the dispatcher does not reproduce it"
}

function New-SqlStep {
    param([string] $Kind, $Row, [int] $From, [int] $To)
    $display = $script:FlipSql.Replace('@To', [string]$To).Replace('@LoaderId', [string]$Row.LoaderId).Replace('@From', [string]$From)
    @{
        Loader = [string]$Row.LoaderName; LoaderId = [int]$Row.LoaderId; TaskName = [string]$Row.TaskName; Kind = $Kind
        Description = ('{0} core.LoaderSchedule.ScheduleSourceId {1} -> {2}' -f $Kind, $From, $To)
        Sql = $script:FlipSql; Parameters = @{ '@To' = $To; '@LoaderId' = [int]$Row.LoaderId; '@From' = $From }
        Arguments = $null; Display = $display
    }
}

#   InitialEnabled: what the task read as when the plan was made (half-switch naming needs
#   it for a loader the run never reached). RequireSource2: re-read the row's source right
#   before this step and refuse unless it is still 2 (a Disable with no Flip before it).
function New-TaskStep {
    param([string] $Kind, $Row, [bool] $InitialEnabled, [switch] $RequireSource2)
    $flag = '/disable'; if ($Kind -eq 'Enable') { $flag = '/enable' }
    @{
        Loader = [string]$Row.LoaderName; LoaderId = [int]$Row.LoaderId; TaskName = [string]$Row.TaskName; Kind = $Kind
        InitialEnabled = $InitialEnabled; RequireSource2 = [bool]$RequireSource2
        Description = ('{0} task {1}' -f $Kind, $Row.TaskName)
        Sql = $null; Parameters = $null
        Arguments = @('/change', '/s', $TaskHost, '/tn', [string]$Row.TaskName, $flag)
        Display = ('schtasks /change /s {0} /tn "{1}" {2}' -f $TaskHost, $Row.TaskName, $flag)
    }
}

# 4. The plan. Writes nothing.
#    @{ Steps; HeldBack = @(@{ Loader; Reason }); Notes = @(string); Unchanged = @(@{ Loader; Reason }) }
function Get-SwitchPlan {
    param(
        [Parameter(Mandatory)] [ValidateSet('Apply', 'Rollback')] [string] $Mode,
        [object[]] $Rows,
        [hashtable] $TaskStates
    )
    $steps     = New-Object System.Collections.Generic.List[object]
    $heldBack  = New-Object System.Collections.Generic.List[object]
    $notes     = New-Object System.Collections.Generic.List[string]
    $unchanged = New-Object System.Collections.Generic.List[object]

    foreach ($row in @($Rows)) {
        $name = [string]$row.LoaderName
        $task = [string]$row.TaskName
        $src  = [int]$row.ScheduleSourceId
        $state = @{ Exists = $false; Enabled = $false; Actions = @() }
        if ($task -and $null -ne $TaskStates -and $TaskStates.ContainsKey($task)) { $state = $TaskStates[$task] }

        if ($script:ReservedTaskNames -contains $task) {
            $heldBack.Add(@{ Loader = $name; Reason = "task $task is a platform task; never switched" })
            continue
        }
        if ($src -ne 1 -and $src -ne 2) {
            $heldBack.Add(@{ Loader = $name; Reason = "unexpected ScheduleSourceId $src" })
            continue
        }
        $isEnabledNote = "${name}: core.LoaderSchedule.IsEnabled = 0, so the dispatcher will not start it whatever its source"

        if ($Mode -eq 'Apply') {
            # Already moved: on the dispatcher with no task left able to start it.
            if ($src -eq 2 -and (-not $state.Exists -or -not $state.Enabled)) {
                $why = 'already switched (source 2, task disabled)'
                if (-not $task) { $why = 'already switched (source 2, no task name)' }
                elseif (-not $state.Exists) { $why = 'already switched (source 2, task not found)' }
                if (-not [bool]$row.IsEnabled) { $notes.Add($isEnabledNote) }
                $unchanged.Add(@{ Loader = $name; Reason = $why })
                continue
            }
            # From here on a source-2 loader's task exists and is enabled: if it is held back,
            # both can start it, and the operator must hear that.
            $bothNote = "$name is on source 2 AND its task is enabled today"
            if (-not $task) {
                $heldBack.Add(@{ Loader = $name; Reason = 'no TaskName in core.LoaderSchedule' })
                continue
            }
            if (-not [bool]$row.IsEnabled) {
                $heldBack.Add(@{ Loader = $name; Reason = 'schedule row is disabled (IsEnabled = 0): the dispatcher would not run it; enable the row first or move it by hand' })
                if ($src -eq 2) { $notes.Add($bothNote) }
                continue
            }
            $reason = Get-HoldBackReason -LoaderName $name -TaskState $state
            if ($reason) {
                $heldBack.Add(@{ Loader = $name; Reason = $reason })
                if ($src -eq 2) { $notes.Add($bothNote) }
                continue
            }
            if ($src -eq 1 -and -not $state.Enabled) {
                # Flipping a paused loader would silently un-pause it on the dispatcher.
                $heldBack.Add(@{ Loader = $name; Reason = 'task is disabled today (paused?): enable it first or move it by hand' })
                continue
            }
            $note = Get-ActionNote -LoaderName $name -TaskState $state
            if ($note) { $notes.Add("${name}: $note") }
            # The task is enabled here.
            if ($src -eq 1) {
                $steps.Add((New-SqlStep -Kind 'Flip' -Row $row -From 1 -To 2))
                $steps.Add((New-TaskStep -Kind 'Disable' -Row $row -InitialEnabled $true))
            } else {
                $steps.Add((New-TaskStep -Kind 'Disable' -Row $row -InitialEnabled $true -RequireSource2))
            }
        } else {
            # Rollback restores what Apply changed, so the Apply hold-back rules do not apply.
            if (-not [bool]$row.IsEnabled) { $notes.Add($isEnabledNote) }
            if ($src -eq 1) {
                $why = 'already on Task Scheduler (source 1)'
                if ($state.Exists -and -not $state.Enabled) { $why = 'on Task Scheduler (source 1) with its task disabled; left as it is' }
                $unchanged.Add(@{ Loader = $name; Reason = $why })
                continue
            }
            if (-not $task) {
                $heldBack.Add(@{ Loader = $name; Reason = 'no TaskName in core.LoaderSchedule; cannot return to Task Scheduler' })
                continue
            }
            if (-not $state.Exists) {
                # Unflipping would leave nothing at all to start it.
                $heldBack.Add(@{ Loader = $name; Reason = 'task not found: left on the dispatcher; recreate the task first' })
                continue
            }
            # Always Enable (idempotent), whatever the task reads as now: the rollback must not
            # depend on the XML parser, and the post-step read-back verifies the result.
            $steps.Add((New-TaskStep -Kind 'Enable' -Row $row -InitialEnabled ([bool]$state.Enabled)))
            $steps.Add((New-SqlStep -Kind 'Unflip' -Row $row -From 2 -To 1))
        }
    }

    foreach ($s in $steps) {
        if ($script:ReservedTaskNames -contains $s.TaskName) { throw "BUG: a planned step targets the platform task $($s.TaskName)" }
    }
    @{ Steps = $steps.ToArray(); HeldBack = $heldBack.ToArray(); Notes = $notes.ToArray(); Unchanged = $unchanged.ToArray() }
}

# 5. -Apply preflight (read-only). Returns the problems; empty = clear to apply.
function Test-ApplyPreflight {
    $problems = New-Object System.Collections.Generic.List[string]
    try {
        $d = Get-TaskState -TaskName '\DLP\Dispatcher'
        if (-not $d.Exists) { $problems.Add('\DLP\Dispatcher does not exist (create it first; see docs/runbooks/loader-dispatcher.md)') }
        elseif (-not $d.Enabled) { $problems.Add('\DLP\Dispatcher is disabled') }
    } catch {
        $problems.Add("could not read \DLP\Dispatcher: $($_.Exception.Message)")
    }
    try {
        $result = & $script:InvokeSqlQuery $script:RecentPassSql @{}
        $rows = @($result)
        if ($rows.Count -eq 0 -or [int]$rows[0].Recent -ne 1) {
            $problems.Add('no core.DispatcherPass completed in the last 15 minutes (is the dispatcher running?)')
        }
    } catch {
        $problems.Add("could not read core.DispatcherPass: $($_.Exception.Message)")
    }
    $problems.ToArray()
}

# 6. Print the plan. Returns the printed lines (the self-test reads them).
function Show-SwitchPlan {
    param([string] $Mode, [hashtable] $Plan)
    $lines = New-Object System.Collections.Generic.List[string]
    $steps = @($Plan.Steps)
    Write-Step ("{0} plan: {1} step(s) for {2} loader(s)" -f $Mode, $steps.Count, @($steps | ForEach-Object { $_.Loader } | Select-Object -Unique).Count)
    foreach ($s in $steps) {
        $line = ('  {0,-20} {1,-8} {2}' -f $s.Loader, $s.Kind, $s.Display)
        $lines.Add($line); Write-Host $line
    }
    if ($steps.Count -eq 0) { $lines.Add('  (no steps)'); Write-Info '(no steps)' }
    $held = @($Plan.HeldBack)
    if ($held.Count -gt 0) {
        Write-Step ("Held back: {0}" -f $held.Count)
        $line = '  (held back loaders stay where they are (on their current source))'
        $lines.Add($line); Write-Info $line.Trim()
        foreach ($h in $held) { $line = ('  {0,-20} {1}' -f $h.Loader, $h.Reason); $lines.Add($line); Write-Host $line -ForegroundColor Yellow }
    }
    $same = @($Plan.Unchanged)
    if ($same.Count -gt 0) {
        Write-Step ("Unchanged: {0}" -f $same.Count)
        foreach ($u in $same) { $line = ('  {0,-20} {1}' -f $u.Loader, $u.Reason); $lines.Add($line); Write-Host $line -ForegroundColor DarkGray }
    }
    $notes = @($Plan.Notes)
    if ($notes.Count -gt 0) {
        Write-Step ("Notes: {0}" -f $notes.Count)
        foreach ($n in $notes) { $line = "  $n"; $lines.Add($line); Write-Host $line -ForegroundColor Yellow }
    }
    $lines.ToArray()
}

# 7. Run the steps in order; stop at the first failure.
#    Returns @{ Success; Done = @(display); Failed; Error; HalfDone = @(loader, definitely on both);
#               Possible = @(loader, step threw so maybe on both); Messages = @(string) }
function Invoke-SwitchPlan {
    param([object[]] $Steps, [string] $Mode)
    $done = New-Object System.Collections.Generic.List[object]
    foreach ($step in @($Steps)) {
        $err = $null
        $unknown = $false        # the step threw: we do not know whether it took effect
        $sourceMoved = $false    # the pre-step re-read found the row no longer on source 2
        try {
            if ($step.Kind -eq 'Flip' -or $step.Kind -eq 'Unflip') {
                $n = $null
                try {
                    $n = & $script:InvokeSqlNonQuery $step.Sql $step.Parameters
                } catch {
                    # A throw is not "0 rows": the UPDATE may have committed before the
                    # connection dropped. Say so, and point at the re-read printed below.
                    $unknown = $true
                    throw ("the outcome of this step is unknown (the UPDATE may or may not have committed): {0} -- state unknown; see State now below" -f $_.Exception.Message)
                }
                $n = [int](@($n)[-1])
                if ($n -ne 1) { throw "expected 1 row affected, got $n (changed elsewhere?)" }
            } else {
                if ($step.RequireSource2) {
                    # Nothing has been done for this loader yet, so a failed read is definite.
                    $res = & $script:InvokeSqlQuery $script:SourceSql @{ '@LoaderId' = [int]$step.LoaderId }
                    $srcRows = @($res)
                    $srcNow = '(no row)'; if ($srcRows.Count -gt 0) { $srcNow = [string]$srcRows[0].ScheduleSourceId }
                    if ($srcNow -ne '2') {
                        $sourceMoved = $true
                        throw ("{0} is no longer on source 2 (reads {1}; changed since the plan was read?); its task was NOT disabled" -f $step.Loader, $srcNow)
                    }
                }
                $r = $null
                try { $r = & $script:InvokeSchtasks $step.Arguments } catch {
                    $unknown = $true
                    throw ("the outcome of this step is unknown (schtasks threw): {0} -- state unknown; see State now below" -f $_.Exception.Message)
                }
                if ($r.ExitCode -ne 0) { throw ("schtasks exited {0}: {1}" -f $r.ExitCode, ([string]$r.Output).Trim()) }
                $want = ($step.Kind -eq 'Enable')
                $after = $null
                try { $after = Get-TaskState -TaskName $step.TaskName } catch {
                    $unknown = $true
                    throw ("the outcome of this step is unknown (schtasks exited 0 but the read-back failed): {0} -- state unknown; see State now below" -f $_.Exception.Message)
                }
                $wantText = 'disabled'; if ($want) { $wantText = 'enabled' }
                $gotText = 'missing'; if ($after.Exists) { $gotText = 'still disabled'; if ($after.Enabled) { $gotText = 'still enabled' } }
                if (-not $after.Exists -or [bool]$after.Enabled -ne $want) {
                    throw ("{0}: schtasks exited 0 but its task {1} is {2} when read back (wanted {3})" -f $step.Loader, $step.TaskName, $gotText, $wantText)
                }
            }
        } catch {
            $err = $_.Exception.Message
        }
        if ($null -ne $err) {
            $messages = New-Object System.Collections.Generic.List[string]
            $halfDone = New-Object System.Collections.Generic.List[string]
            $possible = New-Object System.Collections.Generic.List[string]
            # Judge every loader in the plan by its END state, not by what this run touched: a
            # loader planned only a Disable (already on source 2) is half-switched whether or
            # not its turn came. The planner only plans a Disable for an enabled task, and
            # an Unflip only for a source-2 loader (always paired with an Enable that records
            # what the task read as at plan time).
            foreach ($l in @($Steps | ForEach-Object { $_.Loader } | Select-Object -Unique)) {
                if ($sourceMoved -and $l -eq $step.Loader) { continue }   # re-read says source 1: not half-switched
                $doneKinds = @($done | Where-Object { $_.Loader -eq $l } | ForEach-Object { $_.Kind })
                $planKinds = @($Steps | Where-Object { $_.Loader -eq $l } | ForEach-Object { $_.Kind })
                $both = $false; $finish = ''
                if ($planKinds -contains 'Disable' -and $doneKinds -notcontains 'Disable') {
                    $onSource2 = ($doneKinds -contains 'Flip') -or ($planKinds -notcontains 'Flip')
                    if ($onSource2) { $both = $true; $finish = "Re-run -Apply to finish, or -Rollback -Loader $l." }
                }
                if ($planKinds -contains 'Unflip' -and $doneKinds -notcontains 'Unflip') {
                    $enableStep = @($Steps | Where-Object { $_.Loader -eq $l -and $_.Kind -eq 'Enable' })
                    $initialEnabled = $true   # no Enable planned: nothing would have disabled it
                    if ($enableStep.Count -gt 0) { $initialEnabled = [bool]$enableStep[0].InitialEnabled }
                    $taskEnabled = ($doneKinds -contains 'Enable') -or $initialEnabled
                    if ($taskEnabled) { $both = $true; $finish = "Re-run -Rollback to finish, or -Apply -Loader $l." }
                }
                if ($both) {
                    $halfDone.Add($l)
                    $messages.Add("$l is on the dispatcher AND its task is still enabled; both may start it, the loader lock prevents a double run. $finish")
                }
            }
            # A step that threw may or may not have taken effect (a Flip that committed before
            # the connection dropped; an Enable whose read-back failed).
            if ($unknown -and -not $halfDone.Contains([string]$step.Loader)) {
                $possible.Add([string]$step.Loader)
                $messages.Add("$($step.Loader) is possibly on both the dispatcher and its task; see State now.")
            }
            Write-Host ''
            Write-Host 'Done so far:' -ForegroundColor White
            if ($done.Count -eq 0) { Write-Info '(nothing)' }
            foreach ($d in $done) { Write-Ok ('{0,-20} {1,-8} {2}' -f $d.Loader, $d.Kind, $d.Display) }
            Write-Host 'FAILED:' -ForegroundColor Red
            Write-Host ('    {0,-20} {1,-8} {2}' -f $step.Loader, $step.Kind, $step.Display) -ForegroundColor Red
            Write-Host "    $err" -ForegroundColor Red
            foreach ($m in $messages) { Write-Warn2 $m }
            return [pscustomobject]@{
                Success = $false; Done = @($done | ForEach-Object { $_.Display }); Failed = $step.Display; Error = $err
                HalfDone = $halfDone.ToArray(); Possible = $possible.ToArray(); Messages = $messages.ToArray()
            }
        }
        $done.Add($step)
        Write-Ok ('done  {0,-20} {1,-8} {2}' -f $step.Loader, $step.Kind, $step.Display)
    }
    [pscustomobject]@{ Success = $true; Done = @($done | ForEach-Object { $_.Display }); Failed = $null; Error = $null; HalfDone = @(); Possible = @(); Messages = @() }
}

function Get-TaskStates {
    param([object[]] $Rows)
    $states = @{}
    foreach ($row in @($Rows)) {
        $task = [string]$row.TaskName
        if ($task -and -not $states.ContainsKey($task)) { $states[$task] = Get-TaskState -TaskName $task }
    }
    $states
}

function Show-FinalState {
    param([string] $LoaderFilter)
    $rows = @(Get-LoaderScheduleRows -LoaderFilter $LoaderFilter)
    $states = Get-TaskStates -Rows $rows
    Write-Step 'State now'
    $lines = New-Object System.Collections.Generic.List[string]
    foreach ($row in $rows) {
        $taskText = 'no task name'
        if ($row.TaskName) {
            $st = $states[[string]$row.TaskName]
            $taskText = 'task missing'
            if ($st.Exists) { $taskText = 'task disabled'; if ($st.Enabled) { $taskText = 'task ENABLED' } }
        }
        $srcText = 'Task Scheduler'; if ([int]$row.ScheduleSourceId -eq 2) { $srcText = 'dispatcher' }
        $line = ('  {0,-20} source {1} ({2,-14}) {3,-28} {4}' -f $row.LoaderName, $row.ScheduleSourceId, $srcText, $row.TaskName, $taskText)
        $lines.Add($line); Write-Host $line
    }
    $lines.ToArray()
}

# 8. Main flow. DryRun returns BEFORE any confirmation or Invoke-SwitchPlan, so it can only
#    SELECT and schtasks /query. Returns @{ ExitCode; Plan; Shown; Problems; Run }.
function Invoke-Switch {
    param(
        [Parameter(Mandatory)] [ValidateSet('DryRun', 'Apply', 'Rollback')] [string] $Mode,
        [string] $LoaderFilter,
        [switch] $Force
    )
    $planMode = 'Apply'; if ($Mode -eq 'Rollback') { $planMode = 'Rollback' }
    $result = [pscustomobject]@{ ExitCode = 1; Plan = $null; Shown = @(); Problems = @(); Run = $null; FinalState = @() }

    Write-Step 'Reading core.LoaderSchedule and the \DLP\ tasks (read-only)'
    $rows = @(Get-LoaderScheduleRows -LoaderFilter $LoaderFilter)
    $states = Get-TaskStates -Rows $rows
    Write-Ok ("{0} schedule row(s), {1} task(s) read" -f $rows.Count, $states.Count)

    if ($planMode -eq 'Apply') { $result.Problems = @(Test-ApplyPreflight) }

    $plan = Get-SwitchPlan -Mode $planMode -Rows $rows -TaskStates $states
    $result.Plan = $plan
    $result.Shown = @(Show-SwitchPlan -Mode $planMode -Plan $plan)

    if ($Mode -eq 'DryRun') {
        if (@($result.Problems).Count -gt 0) {
            Write-Step '-Apply would refuse to run now (preflight):'
            foreach ($p in $result.Problems) { Write-Warn2 $p }
        } else {
            Write-Step 'Apply preflight: clear'
        }
        Write-Host ''
        Write-Host 'DRY RUN: nothing was changed.' -ForegroundColor Yellow
        $result.ExitCode = 0
        return $result
    }

    if ($Mode -eq 'Apply' -and @($result.Problems).Count -gt 0) {
        Write-Step 'Apply preflight problems:'
        foreach ($p in $result.Problems) { Write-Warn2 $p }
        if (-not $Force) {
            Write-Host ''
            Write-Host 'Refusing to -Apply (use -Force to override). Nothing was changed.' -ForegroundColor Red
            $result.ExitCode = 1
            return $result
        }
        Write-Host ''
        Write-Host '-Force: PROCEEDING DESPITE THE PREFLIGHT PROBLEMS ABOVE.' -ForegroundColor Red
    }

    if (@($plan.Steps).Count -eq 0) {
        Write-Host ''
        Write-Ok 'Nothing to do.'
        $result.ExitCode = 0
        return $result
    }

    $word = $Mode.ToUpper()
    if (-not $Force) {
        Write-Host ''
        $typed = & $script:ReadConfirmation "Type $word to run the $(@($plan.Steps).Count) step(s) above"
        if ([string]$typed -cne $word) {
            Write-Host 'Not confirmed. Nothing was changed.' -ForegroundColor Yellow
            $result.ExitCode = 1
            return $result
        }
    }

    Write-Step "Running the $Mode plan"
    $run = Invoke-SwitchPlan -Steps $plan.Steps -Mode $Mode
    $result.Run = $run
    # Printed on success AND failure: a failed step's message points the operator here.
    try { $result.FinalState = @(Show-FinalState -LoaderFilter $LoaderFilter) } catch { Write-Warn2 "could not re-read the final state: $($_.Exception.Message)" }
    if ($run.Success) {
        Write-Host ''
        Write-Host "$Mode complete: $(@($run.Done).Count) step(s)." -ForegroundColor Green
        $result.ExitCode = 0
    } else {
        $result.ExitCode = 1
    }
    $result
}

# =========================================================================================
# Self-test
# =========================================================================================
#   Task keys: Enabled; Actions; optional RawXml (returned verbatim), NoSettings (omit
#   <Settings>), EnabledText (the literal <Enabled> text, e.g. '0'). Action keys: Command,
#   Arguments (omitted when the key is absent), Type (anything but 'Exec' writes that element).
function New-FakeTaskXml {
    param([hashtable] $Task)
    if ($Task.ContainsKey('RawXml') -and $Task['RawXml']) { return [string]$Task['RawXml'] }
    $enabled = 'true'; if (-not $Task.Enabled) { $enabled = 'false' }
    if ($Task.ContainsKey('EnabledText') -and $null -ne $Task['EnabledText']) { $enabled = [string]$Task['EnabledText'] }
    $sb = New-Object System.Text.StringBuilder
    [void]$sb.AppendLine('<?xml version="1.0" encoding="UTF-16"?>')
    [void]$sb.AppendLine('')
    [void]$sb.AppendLine('<Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">')
    if (-not ($Task.ContainsKey('NoSettings') -and $Task['NoSettings'])) {
        [void]$sb.AppendLine("  <Settings><MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy><Enabled>$enabled</Enabled></Settings>")
    }
    [void]$sb.AppendLine('  <Actions Context="Author">')
    foreach ($a in @($Task.Actions)) {
        if ($a.ContainsKey('Type') -and $a['Type'] -and $a['Type'] -ne 'Exec') {
            [void]$sb.AppendLine(('    <{0}><ClassId>{{00000000-0000-0000-0000-000000000000}}</ClassId></{0}>' -f $a['Type']))
        } elseif (-not $a.ContainsKey('Arguments')) {
            [void]$sb.AppendLine(('    <Exec><Command>{0}</Command></Exec>' -f [System.Security.SecurityElement]::Escape($a.Command)))
        } else {
            [void]$sb.AppendLine(('    <Exec><Command>{0}</Command><Arguments>{1}</Arguments></Exec>' -f
                [System.Security.SecurityElement]::Escape($a.Command), [System.Security.SecurityElement]::Escape($a.Arguments)))
        }
    }
    [void]$sb.AppendLine('  </Actions>')
    [void]$sb.AppendLine('</Task>')
    $sb.ToString()
}

function New-FakeAction {
    param([string] $LoaderName, [string] $Suffix = '')
    @{ Command = 'cmd.exe'; Arguments = ('/C "%DataLoaderPlatform%\{0}.cmd"{1}' -f $LoaderName, $Suffix) }
}

# Builds the in-memory world and points every seam at it. Each loader spec:
#   @{ Name; Id; Source = 1|2; TaskName; Task = $null (missing) | @{ Enabled; Actions } }
function Initialize-FakeWorld {
    param([object[]] $Loaders)
    $rows = New-Object System.Collections.Generic.List[object]
    $tasks = @{}
    foreach ($l in $Loaders) {
        $isEnabled = $true; if ($l.ContainsKey('IsEnabled')) { $isEnabled = [bool]$l['IsEnabled'] }
        $rows.Add(@{ LoaderName = $l.Name; LoaderId = [int]$l.Id; ScheduleSourceId = [int]$l.Source; TaskName = $l.TaskName; IsEnabled = $isEnabled })
        if ($l.Task) {
            $t = @{}; foreach ($k in $l.Task.Keys) { $t[$k] = $l.Task[$k] }
            $t['Enabled'] = [bool]$l.Task.Enabled; $t['Actions'] = @($l.Task.Actions)
            $tasks[$l.TaskName] = $t
        }
    }
    $tasks['\DLP\Dispatcher'] = @{ Enabled = $true; Actions = @(@{ Command = 'cmd.exe'; Arguments = '/C "%DataLoaderPlatform%\Dispatcher.cmd"' }) }
    $tasks['\DLP\Watchdog']   = @{ Enabled = $true; Actions = @(@{ Command = 'cmd.exe'; Arguments = '/C "%DataLoaderPlatform%\Watchdog.cmd"' }) }

    $script:Fake = @{
        Rows           = $rows
        Tasks          = $tasks
        Calls          = New-Object System.Collections.Generic.List[string]
        RecentPass     = 1
        FailChangeFor  = $null     # task name whose schtasks /change exits 1
        NoEffectFor    = $null     # task name whose schtasks /change exits 0 but changes nothing
        QueryErrorFor  = $null     # task name whose schtasks /query fails with "Access is denied."
        ZeroRowsFor    = $null     # LoaderId whose UPDATE affects 0 rows
        ThrowSqlFor    = $null     # LoaderId whose UPDATE throws (connection lost: outcome unknown)
        ConfirmWith    = $null     # what the fake operator types
        OnConfirm      = $null     # scriptblock run at the prompt: the world changing between plan and run
        Prompts        = New-Object System.Collections.Generic.List[string]
        SchtasksArgs   = New-Object System.Collections.Generic.List[object]   # every schtasks argument list, verbatim
    }

    $script:InvokeSqlQuery = {
        param([string] $Sql, [hashtable] $Parameters)
        if ($Sql -ceq $script:ScheduleSql) {
            $script:Fake.Calls.Add('READ sql LoaderSchedule')
            $out = New-Object System.Collections.Generic.List[object]
            foreach ($r in ($script:Fake.Rows | Sort-Object { $_.LoaderName })) {
                $out.Add([pscustomobject]@{ LoaderName = $r.LoaderName; LoaderId = $r.LoaderId; ScheduleSourceId = [byte]$r.ScheduleSourceId; TaskName = $r.TaskName; IsEnabled = $r.IsEnabled })
            }
            return ,$out.ToArray()
        }
        if ((Test-Path variable:script:SourceSql) -and $Sql -ceq $script:SourceSql) {
            $script:Fake.Calls.Add(('READ sql ScheduleSourceId {0}' -f $Parameters['@LoaderId']))
            $out = @($script:Fake.Rows | Where-Object { $_.LoaderId -eq $Parameters['@LoaderId'] } | ForEach-Object { [pscustomobject]@{ ScheduleSourceId = [byte]$_.ScheduleSourceId } })
            return ,$out
        }
        if ($Sql -ceq $script:RecentPassSql) {
            $script:Fake.Calls.Add('READ sql DispatcherPass')
            return ,@([pscustomobject]@{ Recent = [int]$script:Fake.RecentPass })
        }
        throw "fake: unexpected query: $Sql"
    }
    $script:InvokeSqlNonQuery = {
        param([string] $Sql, [hashtable] $Parameters)
        $script:Fake.Calls.Add(('WRITE sql UPDATE {0} {1}->{2}' -f $Parameters['@LoaderId'], $Parameters['@From'], $Parameters['@To']))
        if ($Sql -cne $script:FlipSql) { throw "fake: unexpected write: $Sql" }
        if ($script:Fake.ThrowSqlFor -eq $Parameters['@LoaderId']) { throw 'fake: A transport-level error has occurred when receiving results from the server.' }
        if ($script:Fake.ZeroRowsFor -eq $Parameters['@LoaderId']) { return 0 }
        $n = 0
        foreach ($r in $script:Fake.Rows) {
            if ($r.LoaderId -eq $Parameters['@LoaderId'] -and $r.ScheduleSourceId -eq $Parameters['@From']) { $r.ScheduleSourceId = [int]$Parameters['@To']; $n++ }
        }
        return $n
    }
    $script:InvokeSchtasks = {
        param([string[]] $Arguments)
        $script:Fake.SchtasksArgs.Add([string[]]@($Arguments))
        $tn = $Arguments[[array]::IndexOf($Arguments, '/tn') + 1]
        if ($Arguments[0] -eq '/query') {
            $script:Fake.Calls.Add("READ schtasks /query $tn")
            if ($script:Fake.QueryErrorFor -eq $tn) { return @{ ExitCode = 1; Output = "ERROR: Access is denied.`r`n" } }
            if (-not $script:Fake.Tasks.ContainsKey($tn)) { return @{ ExitCode = 1; Output = "ERROR: The system cannot find the file specified.`r`n" } }
            return @{ ExitCode = 0; Output = (New-FakeTaskXml -Task $script:Fake.Tasks[$tn]) }
        }
        if ($Arguments[0] -eq '/change') {
            $flag = $Arguments[$Arguments.Count - 1]
            $script:Fake.Calls.Add("WRITE schtasks $flag $tn")
            if ($script:Fake.FailChangeFor -eq $tn) { return @{ ExitCode = 1; Output = "ERROR: Access is denied.`r`n" } }
            if (-not $script:Fake.Tasks.ContainsKey($tn)) { return @{ ExitCode = 1; Output = "ERROR: The system cannot find the file specified.`r`n" } }
            if ($script:Fake.NoEffectFor -ne $tn) {
                $script:Fake.Tasks[$tn].Enabled = ($flag -eq '/enable')
                $script:Fake.Tasks[$tn].Remove('EnabledText'); $script:Fake.Tasks[$tn].Remove('NoSettings')
            }
            return @{ ExitCode = 0; Output = "SUCCESS: The parameters of scheduled task `"$tn`" have been changed.`r`n" }
        }
        throw "fake: unexpected schtasks call: $($Arguments -join ' ')"
    }
    $script:ReadConfirmation = {
        param([string] $Prompt)
        $script:Fake.Calls.Add('CONFIRM')
        if ($null -ne $script:Fake.OnConfirm) { & $script:Fake.OnConfirm }
        $script:Fake.Prompts.Add([string]$Prompt)
        return $script:Fake.ConfirmWith
    }
}

# 3 eligible loaders + 1 two-action task + 1 missing task.
function Initialize-StandardWorld {
    Initialize-FakeWorld -Loaders @(
        @{ Name = 'Alpha';   Id = 1; Source = 1; TaskName = '\DLP\Alpha';   Task = @{ Enabled = $true; Actions = @((New-FakeAction 'Alpha')) } },
        @{ Name = 'Bravo';   Id = 2; Source = 1; TaskName = '\DLP\Bravo';   Task = @{ Enabled = $true; Actions = @((New-FakeAction 'Bravo')) } },
        @{ Name = 'Charlie'; Id = 3; Source = 1; TaskName = '\DLP\Charlie'; Task = @{ Enabled = $true; Actions = @((New-FakeAction 'Charlie')) } },
        @{ Name = 'Delta';   Id = 4; Source = 1; TaskName = '\DLP\Delta';   Task = @{ Enabled = $true; Actions = @((New-FakeAction 'Delta'), @{ Command = 'cmd.exe'; Arguments = '/C "E:\x\merge.cmd"' }) } },
        @{ Name = 'Echo';    Id = 5; Source = 1; TaskName = '\DLP\Echo';    Task = $null }
    )
}

function Get-FakeWrites { @($script:Fake.Calls | Where-Object { $_ -like 'WRITE *' }) }

function Get-FakeRow { param([string] $Name) @($script:Fake.Rows | Where-Object { $_.LoaderName -eq $Name })[0] }

function Get-FakeSnapshot {
    $parts = @()
    foreach ($r in ($script:Fake.Rows | Sort-Object { $_.LoaderId })) { $parts += ('{0}:{1}' -f $r.LoaderName, $r.ScheduleSourceId) }
    foreach ($k in ($script:Fake.Tasks.Keys | Sort-Object)) { $parts += ('{0}:{1}' -f $k, $script:Fake.Tasks[$k].Enabled) }
    $parts -join '|'
}

function Assert-Equal {
    param($Expected, $Actual, [string] $What)
    if ($Expected -cne $Actual) { throw ("{0}: expected '{1}', got '{2}'" -f $What, $Expected, $Actual) }
}

# Runs $Body and requires it to throw an error whose message matches $Pattern.
function Assert-Throws {
    param([scriptblock] $Body, [string] $Pattern, [string] $What)
    $message = $null
    try { & $Body | Out-Null } catch { $message = $_.Exception.Message }
    if ($null -eq $message) { throw "${What}: did not throw" }
    if ($message -notmatch $Pattern) { throw ("{0}: error '{1}' does not match '{2}'" -f $What, $message, $Pattern) }
}

function Get-HeldBackText { param($Plan) (@($Plan.HeldBack) | ForEach-Object { '{0}={1}' -f $_.Loader, $_.Reason }) -join ';' }

# The comment-based help block only (everything up to the first "#>"), so a test that
# looks for a phrase cannot match its own source further down the file.
function Get-ScriptHelpText {
    $all = [System.IO.File]::ReadAllText($PSCommandPath)
    $end = $all.IndexOf('#>')
    if ($end -lt 0) { throw 'no comment-based help block found' }
    $all.Substring(0, $end)
}

function Get-StepText { param($Plan) (@($Plan.Steps) | ForEach-Object { '{0}.{1}' -f $_.Loader, $_.Kind }) -join ',' }

function Invoke-SelfTest {
    Write-Host ''
    Write-Host '=========================================================' -ForegroundColor White
    Write-Host ' Switch-LoadersToDispatcher.ps1 self-test' -ForegroundColor White
    Write-Host ' (the SQL and schtasks seams are swapped for in-memory' -ForegroundColor White
    Write-Host '  recording fakes; never touches a server)' -ForegroundColor White
    Write-Host '=========================================================' -ForegroundColor White

    $script:selfTestPass = 0
    $script:selfTestFail = 0
    $results = New-Object System.Collections.Generic.List[string]

    function Invoke-Case {
        param([string] $Name, [scriptblock] $Body)
        try {
            & $Body | Out-Null
            $results.Add("  PASS  $Name")
            $script:selfTestPass++
        } catch {
            $results.Add(("  FAIL  {0} -- {1}" -f $Name, $_.Exception.Message))
            $script:selfTestFail++
        }
    }

    Invoke-Case '1 dry run: Flip then Disable per eligible loader, 2 held back with reasons, ZERO writes' {
        Initialize-StandardWorld
        $r = Invoke-Switch -Mode DryRun
        Assert-Equal 0 $r.ExitCode 'exit code'
        $kinds = (@($r.Plan.Steps) | ForEach-Object { '{0}.{1}' -f $_.Loader, $_.Kind }) -join ','
        Assert-Equal 'Alpha.Flip,Alpha.Disable,Bravo.Flip,Bravo.Disable,Charlie.Flip,Charlie.Disable' $kinds 'planned steps'
        $shown = @($r.Shown)
        foreach ($l in 'Alpha', 'Bravo', 'Charlie') {
            $iFlip = -1; $iDis = -1
            for ($i = 0; $i -lt $shown.Count; $i++) {
                if ($iFlip -lt 0 -and $shown[$i] -match "^\s*$l\s+Flip\b") { $iFlip = $i }
                if ($iDis -lt 0 -and $shown[$i] -match "^\s*$l\s+Disable\b") { $iDis = $i }
            }
            if ($iFlip -lt 0 -or $iDis -lt 0 -or $iFlip -gt $iDis) { throw "printed plan does not show $l Flip before $l Disable" }
        }
        $held = (@($r.Plan.HeldBack) | ForEach-Object { '{0}={1}' -f $_.Loader, $_.Reason }) -join ';'
        Assert-Equal 'Delta=2 actions (only Delta.cmd can move);Echo=task not found' $held 'held back'
        if (-not (@($shown) -match 'Delta.*2 actions')) { throw 'held-back Delta not printed' }
        Assert-Equal 0 @(Get-FakeWrites).Count 'writes recorded'
        if ($script:Fake.Calls -contains 'CONFIRM') { throw 'dry run asked for confirmation' }
    }

    Invoke-Case '2 apply: UPDATE(1->2) then /disable per loader; final source 2 + disabled; held back untouched' {
        Initialize-StandardWorld
        $script:Fake.ConfirmWith = 'APPLY'
        $r = Invoke-Switch -Mode Apply
        Assert-Equal 0 $r.ExitCode 'exit code'
        $expected = @(
            'WRITE sql UPDATE 1 1->2', 'WRITE schtasks /disable \DLP\Alpha',
            'WRITE sql UPDATE 2 1->2', 'WRITE schtasks /disable \DLP\Bravo',
            'WRITE sql UPDATE 3 1->2', 'WRITE schtasks /disable \DLP\Charlie') -join ','
        Assert-Equal $expected ((Get-FakeWrites) -join ',') 'write order'
        foreach ($l in 'Alpha', 'Bravo', 'Charlie') {
            Assert-Equal 2 (Get-FakeRow $l).ScheduleSourceId "$l source"
            Assert-Equal $false $script:Fake.Tasks["\DLP\$l"].Enabled "$l task enabled"
        }
        Assert-Equal 1 (Get-FakeRow 'Delta').ScheduleSourceId 'Delta source'
        Assert-Equal $true $script:Fake.Tasks['\DLP\Delta'].Enabled 'Delta task enabled'
        Assert-Equal 1 (Get-FakeRow 'Echo').ScheduleSourceId 'Echo source'
    }

    Invoke-Case '3 apply twice: the second run plans no steps and writes nothing' {
        Initialize-StandardWorld
        $script:Fake.ConfirmWith = 'APPLY'
        $r1 = Invoke-Switch -Mode Apply
        Assert-Equal 0 $r1.ExitCode 'first exit code'
        $script:Fake.Calls.Clear()
        $r2 = Invoke-Switch -Mode Apply
        Assert-Equal 0 $r2.ExitCode 'second exit code'
        Assert-Equal 0 @($r2.Plan.Steps).Count 'second plan steps'
        Assert-Equal 0 @(Get-FakeWrites).Count 'second run writes'
    }

    Invoke-Case '4 apply, /disable fails for loader 2: exit 1, loader 1 done, loader 2 flipped + enabled and named, loader 3 untouched' {
        Initialize-StandardWorld
        $script:Fake.ConfirmWith = 'APPLY'
        $script:Fake.FailChangeFor = '\DLP\Bravo'
        $r = Invoke-Switch -Mode Apply
        Assert-Equal 1 $r.ExitCode 'exit code'
        Assert-Equal 2 (Get-FakeRow 'Alpha').ScheduleSourceId 'Alpha source'
        Assert-Equal $false $script:Fake.Tasks['\DLP\Alpha'].Enabled 'Alpha task enabled'
        Assert-Equal 2 (Get-FakeRow 'Bravo').ScheduleSourceId 'Bravo source'
        Assert-Equal $true $script:Fake.Tasks['\DLP\Bravo'].Enabled 'Bravo task enabled'
        Assert-Equal 1 (Get-FakeRow 'Charlie').ScheduleSourceId 'Charlie source'
        Assert-Equal $true $script:Fake.Tasks['\DLP\Charlie'].Enabled 'Charlie task enabled'
        $msg = @($r.Run.Messages) -join "`n"
        if ($msg -notmatch 'Bravo is on the dispatcher AND its task is still enabled') { throw "message does not name Bravo: $msg" }
        if ($msg -match 'Alpha is on the dispatcher') { throw 'message wrongly names Alpha' }
        Assert-Equal 'Bravo' (@($r.Run.HalfDone) -join ',') 'half-done loaders'
    }

    Invoke-Case '5 rollback after apply: /enable then UPDATE(2->1) per loader; final state equals the initial state' {
        Initialize-StandardWorld
        $initial = Get-FakeSnapshot
        $script:Fake.ConfirmWith = 'APPLY'
        $r1 = Invoke-Switch -Mode Apply
        Assert-Equal 0 $r1.ExitCode 'apply exit code'
        $script:Fake.Calls.Clear()
        $script:Fake.ConfirmWith = 'ROLLBACK'
        $r2 = Invoke-Switch -Mode Rollback
        Assert-Equal 0 $r2.ExitCode 'rollback exit code'
        $expected = @(
            'WRITE schtasks /enable \DLP\Alpha',   'WRITE sql UPDATE 1 2->1',
            'WRITE schtasks /enable \DLP\Bravo',   'WRITE sql UPDATE 2 2->1',
            'WRITE schtasks /enable \DLP\Charlie', 'WRITE sql UPDATE 3 2->1') -join ','
        Assert-Equal $expected ((Get-FakeWrites) -join ',') 'rollback write order'
        Assert-Equal $initial (Get-FakeSnapshot) 'final state'
    }

    Invoke-Case '6 -Loader: only that loader''s steps (case-insensitive); an unknown name fails' {
        Initialize-StandardWorld
        $script:Fake.ConfirmWith = 'APPLY'
        $r = Invoke-Switch -Mode Apply -LoaderFilter 'bravo'
        Assert-Equal 0 $r.ExitCode 'exit code'
        Assert-Equal 'Bravo,Bravo' ((@($r.Plan.Steps) | ForEach-Object { $_.Loader }) -join ',') 'planned loaders'
        Assert-Equal 'WRITE sql UPDATE 2 1->2,WRITE schtasks /disable \DLP\Bravo' ((Get-FakeWrites) -join ',') 'writes'
        if (@($script:Fake.Calls | Where-Object { $_ -match 'Alpha|Charlie|Delta|Echo' }).Count -gt 0) { throw 'touched another loader''s task' }
        $threw = $false
        try { $null = Invoke-Switch -Mode DryRun -LoaderFilter 'Zulu' } catch { $threw = $true; if ($_.Exception.Message -notmatch 'Zulu') { throw "error does not name Zulu: $($_.Exception.Message)" } }
        if (-not $threw) { throw 'unknown loader did not fail' }
    }

    Invoke-Case '7 preflight: no recent dispatcher pass refuses -Apply with the reason; -Force proceeds' {
        Initialize-StandardWorld
        $script:Fake.ConfirmWith = 'APPLY'
        $script:Fake.RecentPass = 0
        $r = Invoke-Switch -Mode Apply
        Assert-Equal 1 $r.ExitCode 'exit code without -Force'
        if ((@($r.Problems) -join ' ') -notmatch 'core\.DispatcherPass') { throw "reason not given: $(@($r.Problems) -join ' ')" }
        Assert-Equal 0 @(Get-FakeWrites).Count 'writes without -Force'
        if ($script:Fake.Calls -contains 'CONFIRM') { throw 'asked for confirmation after a failed preflight' }
        $script:Fake.Tasks['\DLP\Dispatcher'].Enabled = $false
        $r1b = Invoke-Switch -Mode Apply
        if ((@($r1b.Problems) -join ' ') -notmatch 'Dispatcher.*disabled') { throw "disabled \DLP\Dispatcher not reported: $(@($r1b.Problems) -join ' ')" }
        $r2 = Invoke-Switch -Mode Apply -Force
        Assert-Equal 0 $r2.ExitCode 'exit code with -Force'
        Assert-Equal 6 @(Get-FakeWrites).Count 'writes with -Force'
        if ($script:Fake.Calls -contains 'CONFIRM') { throw '-Force still asked for confirmation' }
    }

    Invoke-Case '8 an UPDATE that affects 0 rows fails the step (and the disable after it never runs)' {
        Initialize-StandardWorld
        $script:Fake.ConfirmWith = 'APPLY'
        $script:Fake.ZeroRowsFor = 2
        $r = Invoke-Switch -Mode Apply
        Assert-Equal 1 $r.ExitCode 'exit code'
        if ($r.Run.Error -notmatch 'expected 1 row affected, got 0') { throw "unexpected error: $($r.Run.Error)" }
        Assert-Equal $true $script:Fake.Tasks['\DLP\Bravo'].Enabled 'Bravo task enabled'
        if ($script:Fake.Calls -contains 'WRITE schtasks /disable \DLP\Bravo') { throw 'disabled Bravo after its UPDATE failed' }
        Assert-Equal 1 (Get-FakeRow 'Charlie').ScheduleSourceId 'Charlie source'
    }

    Invoke-Case '9 every SQL the plan can generate is the one UPDATE, LoaderId never in SET' {
        $pattern = '^UPDATE core\.LoaderSchedule SET ScheduleSourceId = @To WHERE LoaderId = @LoaderId AND ScheduleSourceId = @From;$'
        Initialize-FakeWorld -Loaders @(
            @{ Name = 'A'; Id = 1; Source = 1; TaskName = '\DLP\A'; Task = @{ Enabled = $true;  Actions = @((New-FakeAction 'A')) } },
            @{ Name = 'B'; Id = 2; Source = 2; TaskName = '\DLP\B'; Task = @{ Enabled = $true;  Actions = @((New-FakeAction 'B')) } },
            @{ Name = 'C'; Id = 3; Source = 2; TaskName = '\DLP\C'; Task = @{ Enabled = $false; Actions = @((New-FakeAction 'C')) } },
            @{ Name = 'D'; Id = 4; Source = 2; TaskName = '\DLP\D'; Task = $null },
            @{ Name = 'E'; Id = 5; Source = 1; TaskName = '\DLP\E'; Task = @{ Enabled = $false; Actions = @((New-FakeAction 'E')) } },
            @{ Name = 'F'; Id = 6; Source = 1; TaskName = '\DLP\F'; Task = @{ Enabled = $true;  Actions = @((New-FakeAction 'F')) } }
        )
        $rows = Get-LoaderScheduleRows
        $states = @{}; foreach ($row in $rows) { $states[$row.TaskName] = Get-TaskState -TaskName $row.TaskName }
        $sqlSteps = 0
        foreach ($mode in 'Apply', 'Rollback') {
            $plan = Get-SwitchPlan -Mode $mode -Rows $rows -TaskStates $states
            foreach ($s in @($plan.Steps)) {
                if ($s.Kind -eq 'Flip' -or $s.Kind -eq 'Unflip') {
                    $sqlSteps++
                    if ($s.Sql -cnotmatch $pattern) { throw "plan SQL is not the one UPDATE: $($s.Sql)" }
                    Assert-Equal '@From,@LoaderId,@To' ((@($s.Parameters.Keys) | Sort-Object) -join ',') 'parameter names'
                    if ($s.Display -match 'SET[^W]*LoaderId') { throw "LoaderId in SET: $($s.Display)" }
                } elseif ($s.Sql) { throw "a $($s.Kind) step carries SQL" }
            }
        }
        if ($sqlSteps -lt 4) { throw "expected at least 4 SQL steps across both modes, got $sqlSteps" }
        if ($script:FlipSql -cnotmatch $pattern) { throw 'the script constant drifted' }
    }

    Invoke-Case '10 a StormVista-style redirect after the .cmd is eligible and produces the note' {
        Initialize-FakeWorld -Loaders @(
            @{ Name = 'StormVista'; Id = 9; Source = 1; TaskName = '\DLP\Storm Vista'
               Task = @{ Enabled = $true; Actions = @((New-FakeAction 'StormVista' ' > "%DataLoaderPlatform%\task_output.log" 2>&1')) } }
        )
        $r = Invoke-Switch -Mode DryRun
        Assert-Equal 0 @($r.Plan.HeldBack).Count 'held back'
        Assert-Equal 'Flip,Disable' ((@($r.Plan.Steps) | ForEach-Object { $_.Kind }) -join ',') 'steps'
        $notes = @($r.Plan.Notes) -join "`n"
        $want = 'StormVista: action also redirects output (> "%DataLoaderPlatform%\task_output.log" 2>&1); the dispatcher does not reproduce it'
        if (-not ($notes.Contains($want))) { throw "note missing; notes: $notes" }
        Assert-Equal $null (Get-HoldBackReason -LoaderName 'StormVista' -TaskState (Get-TaskState -TaskName '\DLP\Storm Vista')) 'hold-back reason'
    }

    Invoke-Case '11 no step ever targets \DLP\Watchdog or \DLP\Dispatcher, even when a schedule row names one' {
        Initialize-FakeWorld -Loaders @(
            @{ Name = 'Alpha';      Id = 1; Source = 1; TaskName = '\DLP\Alpha';      Task = @{ Enabled = $true; Actions = @((New-FakeAction 'Alpha')) } },
            @{ Name = 'Watchdog';   Id = 7; Source = 1; TaskName = '\DLP\Watchdog';   Task = @{ Enabled = $true; Actions = @((New-FakeAction 'Watchdog')) } },
            @{ Name = 'Dispatcher'; Id = 8; Source = 2; TaskName = '\DLP\Dispatcher'; Task = @{ Enabled = $false; Actions = @((New-FakeAction 'Dispatcher')) } }
        )
        $script:Fake.Tasks['\DLP\Dispatcher'].Enabled = $true   # keep the preflight happy
        $script:Fake.ConfirmWith = 'APPLY'
        $r1 = Invoke-Switch -Mode Apply
        Assert-Equal 0 $r1.ExitCode 'apply exit code'
        $script:Fake.ConfirmWith = 'ROLLBACK'
        $r2 = Invoke-Switch -Mode Rollback
        Assert-Equal 0 $r2.ExitCode 'rollback exit code'
        foreach ($p in @($r1.Plan, $r2.Plan)) {
            foreach ($s in @($p.Steps)) {
                if ($s.Loader -ne 'Alpha') { throw "a step targets $($s.Loader) ($($s.TaskName))" }
            }
        }
        $bad = @(Get-FakeWrites | Where-Object { $_ -match 'Watchdog|Dispatcher| 7 | 8 ' })
        if ($bad.Count -gt 0) { throw "reserved task or its row written: $($bad -join ', ')" }
        if (@($r1.Plan.HeldBack | Where-Object { $_.Loader -eq 'Watchdog' }).Count -ne 1) { throw 'Watchdog row not listed as held back' }
    }

    Invoke-Case '12 dry run can never reach a write seam, even with a stale preflight and everything eligible' {
        Initialize-StandardWorld
        $script:Fake.RecentPass = 0
        $script:InvokeSqlNonQuery = { param($Sql, $Parameters) $script:Fake.Calls.Add('WRITE sql (dry run reached the write seam)'); throw 'dry run reached InvokeSqlNonQuery' }
        $r = Invoke-Switch -Mode DryRun -Force
        Assert-Equal 0 $r.ExitCode 'exit code'
        if (@($r.Plan.Steps).Count -ne 6) { throw 'dry run did not plan the steps it should preview' }
        Assert-Equal 0 @(Get-FakeWrites).Count 'writes recorded'
        $changes = @($script:Fake.Calls | Where-Object { $_ -match '/change|/enable|/disable|/create|/delete|/run' })
        Assert-Equal 0 $changes.Count 'schtasks calls other than /query'
        if ($script:Fake.Calls -contains 'CONFIRM') { throw 'dry run asked for confirmation' }
    }

    Invoke-Case '13 apply re-run, only a Disable planned and it fails: that loader is named half-switched (from end state)' {
        Initialize-FakeWorld -Loaders @(
            @{ Name = 'Alpha'; Id = 1; Source = 2; TaskName = '\DLP\Alpha'; Task = @{ Enabled = $true; Actions = @((New-FakeAction 'Alpha')) } }
        )
        $script:Fake.ConfirmWith = 'APPLY'
        $script:Fake.FailChangeFor = '\DLP\Alpha'
        $r = Invoke-Switch -Mode Apply
        Assert-Equal 1 $r.ExitCode 'exit code'
        Assert-Equal 'Alpha.Disable' (Get-StepText $r.Plan) 'planned steps'
        Assert-Equal 'Alpha' (@($r.Run.HalfDone) -join ',') 'half-done loaders'
        if ((@($r.Run.Messages) -join "`n") -notmatch 'Alpha is on the dispatcher AND its task is still enabled') { throw "Alpha not named: $(@($r.Run.Messages) -join ' ')" }
    }

    Invoke-Case '14 apply fails early: a LATER loader already on source 2 with only a Disable planned is still named' {
        Initialize-FakeWorld -Loaders @(
            @{ Name = 'Alpha'; Id = 1; Source = 1; TaskName = '\DLP\Alpha'; Task = @{ Enabled = $true; Actions = @((New-FakeAction 'Alpha')) } },
            @{ Name = 'Bravo'; Id = 2; Source = 2; TaskName = '\DLP\Bravo'; Task = @{ Enabled = $true; Actions = @((New-FakeAction 'Bravo')) } }
        )
        $script:Fake.ConfirmWith = 'APPLY'
        $script:Fake.ZeroRowsFor = 1
        $r = Invoke-Switch -Mode Apply
        Assert-Equal 1 $r.ExitCode 'exit code'
        Assert-Equal 'Bravo' (@($r.Run.HalfDone) -join ',') 'half-done loaders'
    }

    Invoke-Case '15 rollback, Unflip affects 0 rows: the loader is named on the dispatcher AND its task enabled' {
        Initialize-FakeWorld -Loaders @(
            @{ Name = 'Alpha'; Id = 1; Source = 2; TaskName = '\DLP\Alpha'; Task = @{ Enabled = $true; Actions = @((New-FakeAction 'Alpha')) } }
        )
        $script:Fake.ConfirmWith = 'ROLLBACK'
        $script:Fake.ZeroRowsFor = 1
        $r = Invoke-Switch -Mode Rollback
        Assert-Equal 1 $r.ExitCode 'exit code'
        if ($r.Run.Error -notmatch 'expected 1 row affected, got 0') { throw "unexpected error: $($r.Run.Error)" }
        Assert-Equal 'Alpha' (@($r.Run.HalfDone) -join ',') 'half-done loaders'
        if ((@($r.Run.Messages) -join "`n") -notmatch 'Alpha is on the dispatcher AND its task is still enabled') { throw "Alpha not named: $(@($r.Run.Messages) -join ' ')" }
    }

    Invoke-Case '16 task XML whose root is not a Task Scheduler <Task> fails the run loudly' {
        foreach ($raw in @(
                '<?xml version="1.0"?><Error xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task"><Settings><Enabled>false</Enabled></Settings></Error>',
                '<?xml version="1.0"?><Task xmlns="urn:not-the-task-namespace"><Settings><Enabled>false</Enabled></Settings></Task>')) {
            Initialize-FakeWorld -Loaders @(
                @{ Name = 'Alpha'; Id = 1; Source = 2; TaskName = '\DLP\Alpha'; Task = @{ Enabled = $false; RawXml = $raw; Actions = @() } }
            )
            Assert-Throws { Invoke-Switch -Mode DryRun } 'Alpha.*not a Task Scheduler' 'wrong root'
            Assert-Equal 0 @(Get-FakeWrites).Count 'writes'
        }
    }

    Invoke-Case '17 task XML: no <Settings> reads enabled; <Enabled>0</Enabled> and false read disabled; absent <Enabled> reads enabled' {
        Initialize-FakeWorld -Loaders @(
            @{ Name = 'A'; Id = 1; Source = 1; TaskName = '\DLP\A'; Task = @{ Enabled = $true;  NoSettings = $true;  Actions = @((New-FakeAction 'A')) } },
            @{ Name = 'B'; Id = 2; Source = 1; TaskName = '\DLP\B'; Task = @{ Enabled = $true;  EnabledText = '0';   Actions = @((New-FakeAction 'B')) } },
            @{ Name = 'C'; Id = 3; Source = 1; TaskName = '\DLP\C'; Task = @{ Enabled = $false;                      Actions = @((New-FakeAction 'C')) } },
            @{ Name = 'D'; Id = 4; Source = 1; TaskName = '\DLP\D'; Task = @{ Enabled = $true;  RawXml = ('<?xml version="1.0"?><Task xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task"><Settings><Priority>7</Priority></Settings>' +
                '<Actions><Exec><Command>cmd.exe</Command><Arguments>/C "%DataLoaderPlatform%\D.cmd"</Arguments></Exec></Actions></Task>'); Actions = @() } }
        )
        Assert-Equal $true  (Get-TaskState -TaskName '\DLP\A').Enabled 'no Settings'
        Assert-Equal $false (Get-TaskState -TaskName '\DLP\B').Enabled 'Enabled=0'
        Assert-Equal $false (Get-TaskState -TaskName '\DLP\C').Enabled 'Enabled=false'
        Assert-Equal $true  (Get-TaskState -TaskName '\DLP\D').Enabled 'Settings without Enabled'
    }

    Invoke-Case '18 rollback always plans the Enable for a source-2 loader whose task exists, even if it already reads enabled' {
        Initialize-FakeWorld -Loaders @(
            @{ Name = 'Alpha'; Id = 1; Source = 2; TaskName = '\DLP\Alpha'; Task = @{ Enabled = $true;  Actions = @((New-FakeAction 'Alpha')) } },
            @{ Name = 'Bravo'; Id = 2; Source = 2; TaskName = '\DLP\Bravo'; Task = @{ Enabled = $false; Actions = @((New-FakeAction 'Bravo')) } }
        )
        $script:Fake.ConfirmWith = 'ROLLBACK'
        $r = Invoke-Switch -Mode Rollback
        Assert-Equal 0 $r.ExitCode 'exit code'
        Assert-Equal 'Alpha.Enable,Alpha.Unflip,Bravo.Enable,Bravo.Unflip' (Get-StepText $r.Plan) 'planned steps'
        Assert-Equal 'WRITE schtasks /enable \DLP\Alpha,WRITE sql UPDATE 1 2->1,WRITE schtasks /enable \DLP\Bravo,WRITE sql UPDATE 2 2->1' ((Get-FakeWrites) -join ',') 'writes'
    }

    Invoke-Case '19 IsEnabled = 0: Apply holds it back with the reason; Rollback only notes it' {
        Initialize-FakeWorld -Loaders @(
            @{ Name = 'Alpha'; Id = 1; Source = 1; IsEnabled = $false; TaskName = '\DLP\Alpha'; Task = @{ Enabled = $true;  Actions = @((New-FakeAction 'Alpha')) } },
            @{ Name = 'Bravo'; Id = 2; Source = 2; IsEnabled = $false; TaskName = '\DLP\Bravo'; Task = @{ Enabled = $false; Actions = @((New-FakeAction 'Bravo')) } }
        )
        $r = Invoke-Switch -Mode DryRun
        Assert-Equal 'Alpha=schedule row is disabled (IsEnabled = 0): the dispatcher would not run it; enable the row first or move it by hand' (Get-HeldBackText $r.Plan) 'apply held back'
        Assert-Equal '' (Get-StepText $r.Plan) 'apply steps'
        $rows = Get-LoaderScheduleRows
        $rb = Get-SwitchPlan -Mode Rollback -Rows $rows -TaskStates (Get-TaskStates -Rows $rows)
        Assert-Equal '' (Get-HeldBackText $rb) 'rollback held back'
        Assert-Equal 'Bravo.Enable,Bravo.Unflip' (Get-StepText $rb) 'rollback steps'
        if ((@($rb.Notes) -join "`n") -notmatch 'Bravo.*IsEnabled = 0') { throw "rollback note missing: $(@($rb.Notes) -join ' ')" }
    }

    Invoke-Case '20 Apply holds back a source-1 loader whose task is disabled today' {
        Initialize-FakeWorld -Loaders @(
            @{ Name = 'Alpha'; Id = 1; Source = 1; TaskName = '\DLP\Alpha'; Task = @{ Enabled = $false; Actions = @((New-FakeAction 'Alpha')) } }
        )
        $r = Invoke-Switch -Mode DryRun
        Assert-Equal 'Alpha=task is disabled today (paused?): enable it first or move it by hand' (Get-HeldBackText $r.Plan) 'held back'
        Assert-Equal '' (Get-StepText $r.Plan) 'steps'
    }

    Invoke-Case '21 typed confirmation: anything but the exact word exits 1, writes nothing, and the prompt was shown' {
        foreach ($typed in @('apply', 'APPLY ', 'yes', $null)) {
            Initialize-StandardWorld
            $script:Fake.ConfirmWith = $typed
            $r = Invoke-Switch -Mode Apply
            Assert-Equal 1 $r.ExitCode "exit code for '$typed'"
            Assert-Equal 0 @(Get-FakeWrites).Count "writes for '$typed'"
            if (@($script:Fake.Prompts | Where-Object { $_ -match 'Type APPLY' }).Count -ne 1) { throw "APPLY prompt not shown for '$typed'" }
        }
        foreach ($typed in @('rollback', 'ROLLBACK ', 'yes', $null)) {
            Initialize-FakeWorld -Loaders @(
                @{ Name = 'Alpha'; Id = 1; Source = 2; TaskName = '\DLP\Alpha'; Task = @{ Enabled = $false; Actions = @((New-FakeAction 'Alpha')) } }
            )
            $script:Fake.ConfirmWith = $typed
            $r = Invoke-Switch -Mode Rollback
            Assert-Equal 1 $r.ExitCode "exit code for '$typed'"
            Assert-Equal 0 @(Get-FakeWrites).Count "writes for '$typed'"
            if (@($script:Fake.Prompts | Where-Object { $_ -match 'Type ROLLBACK' }).Count -ne 1) { throw "ROLLBACK prompt not shown for '$typed'" }
        }
    }

    Invoke-Case '22 /change exits 0 but the read-back shows the wrong state: the step fails and names the loader' {
        Initialize-StandardWorld
        $script:Fake.ConfirmWith = 'APPLY'
        $script:Fake.NoEffectFor = '\DLP\Bravo'
        $r = Invoke-Switch -Mode Apply
        Assert-Equal 1 $r.ExitCode 'exit code'
        if ($r.Run.Error -notmatch '^Bravo: schtasks exited 0 but .*still enabled when read back') { throw "unexpected error: $($r.Run.Error)" }
        Assert-Equal 'Bravo' (@($r.Run.HalfDone) -join ',') 'half-done loaders'
        Assert-Equal 1 (Get-FakeRow 'Charlie').ScheduleSourceId 'Charlie source'
    }

    Invoke-Case '23 rollback, the Enable fails: no half-switch message, nothing unflipped' {
        Initialize-FakeWorld -Loaders @(
            @{ Name = 'Alpha'; Id = 1; Source = 2; TaskName = '\DLP\Alpha'; Task = @{ Enabled = $false; Actions = @((New-FakeAction 'Alpha')) } },
            @{ Name = 'Bravo'; Id = 2; Source = 2; TaskName = '\DLP\Bravo'; Task = @{ Enabled = $false; Actions = @((New-FakeAction 'Bravo')) } }
        )
        $script:Fake.ConfirmWith = 'ROLLBACK'
        $script:Fake.FailChangeFor = '\DLP\Alpha'
        $r = Invoke-Switch -Mode Rollback
        Assert-Equal 1 $r.ExitCode 'exit code'
        Assert-Equal 0 @($r.Run.Messages).Count 'half-switch messages'
        Assert-Equal 0 @($r.Run.HalfDone).Count 'half-done loaders'
        Assert-Equal 0 @(Get-FakeWrites | Where-Object { $_ -like 'WRITE sql*' }).Count 'SQL writes'
        Assert-Equal 2 (Get-FakeRow 'Alpha').ScheduleSourceId 'Alpha source'
    }

    Invoke-Case '24 the SQL seam throws: the step fails as outcome unknown, pointing at State now, which is printed' {
        Initialize-StandardWorld
        $script:Fake.ConfirmWith = 'APPLY'
        $script:Fake.ThrowSqlFor = 2
        $r = Invoke-Switch -Mode Apply
        Assert-Equal 1 $r.ExitCode 'exit code'
        if ($r.Run.Error -notmatch 'outcome of this step is unknown') { throw "error does not say outcome unknown: $($r.Run.Error)" }
        if ($r.Run.Error -notmatch 'state unknown; see State now below') { throw "error does not point at State now: $($r.Run.Error)" }
        if (-not (@($r.FinalState) -match '^\s*Bravo\s+source')) { throw "State now not printed: $(@($r.FinalState) -join ' | ')" }
        if ($script:Fake.Calls -contains 'WRITE schtasks /disable \DLP\Bravo') { throw 'disabled Bravo after its UPDATE threw' }
    }

    Invoke-Case '25 schtasks /query failing with anything but "not found" (Access is denied.) fails the run' {
        Initialize-StandardWorld
        $script:Fake.ConfirmWith = 'APPLY'
        $script:Fake.QueryErrorFor = '\DLP\Bravo'
        Assert-Throws { Invoke-Switch -Mode DryRun } 'Bravo.*Access is denied' 'dry run'
        Assert-Throws { Invoke-Switch -Mode Apply } 'Bravo.*Access is denied' 'apply'
        Assert-Equal 0 @(Get-FakeWrites).Count 'writes'
    }

    Invoke-Case '26 an Exec with no Arguments and a non-Exec action are held back with a clear reason' {
        Initialize-FakeWorld -Loaders @(
            @{ Name = 'Alpha'; Id = 1; Source = 1; TaskName = '\DLP\Alpha'; Task = @{ Enabled = $true; Actions = @(@{ Command = 'cmd.exe' }) } },
            @{ Name = 'Bravo'; Id = 2; Source = 1; TaskName = '\DLP\Bravo'; Task = @{ Enabled = $true; Actions = @(@{ Type = 'ComHandler' }) } }
        )
        $r = Invoke-Switch -Mode DryRun
        Assert-Equal '' (Get-StepText $r.Plan) 'steps'
        $held = @($r.Plan.HeldBack)
        $a = @($held | Where-Object { $_.Loader -eq 'Alpha' })[0].Reason
        $b = @($held | Where-Object { $_.Loader -eq 'Bravo' })[0].Reason
        if ($a -cne 'action does not run %DataLoaderPlatform%\Alpha.cmd: cmd.exe') { throw "Alpha reason: $a" }
        if ($b -cne 'action is a ComHandler action, not a command (only %DataLoaderPlatform%\Bravo.cmd can move)') { throw "Bravo reason: $b" }
    }

    Invoke-Case '27 every schtasks call carries /s <TaskHost> and /tn with the exact task name (space included)' {
        Initialize-FakeWorld -Loaders @(
            @{ Name = 'EnergyAspects'; Id = 1; Source = 1; TaskName = '\DLP\Energy Aspects'; Task = @{ Enabled = $true; Actions = @((New-FakeAction 'EnergyAspects')) } }
        )
        $script:Fake.ConfirmWith = 'APPLY'
        $r = Invoke-Switch -Mode Apply
        Assert-Equal 0 $r.ExitCode 'exit code'
        $mine = @($script:Fake.SchtasksArgs | Where-Object { ($_ -join '|') -match 'Energy' })
        $kinds = @($mine | ForEach-Object { $_[0] } | Select-Object -Unique) -join ','
        Assert-Equal '/query,/change' $kinds 'call kinds'
        foreach ($a in $script:Fake.SchtasksArgs) {
            $iS = [array]::IndexOf($a, '/s'); $iT = [array]::IndexOf($a, '/tn')
            if ($iS -lt 0 -or $a[$iS + 1] -cne $TaskHost) { throw "no /s $TaskHost in: $($a -join ' ')" }
            if ($iT -lt 0) { throw "no /tn in: $($a -join ' ')" }
        }
        foreach ($a in $mine) { Assert-Equal '\DLP\Energy Aspects' $a[[array]::IndexOf($a, '/tn') + 1] '/tn value' }
    }

    Invoke-Case '28 wording: held back loaders stay where they are; Apply lists a source-2 loader with no task as unchanged' {
        Initialize-FakeWorld -Loaders @(
            @{ Name = 'Alpha'; Id = 1; Source = 2; TaskName = '\DLP\Alpha'; Task = $null },
            @{ Name = 'Bravo'; Id = 2; Source = 1; TaskName = '\DLP\Bravo'; Task = $null }
        )
        $r = Invoke-Switch -Mode DryRun
        Assert-Equal 'Bravo=task not found' (Get-HeldBackText $r.Plan) 'held back'
        $u = (@($r.Plan.Unchanged) | ForEach-Object { '{0}={1}' -f $_.Loader, $_.Reason }) -join ';'
        Assert-Equal 'Alpha=already switched (source 2, task not found)' $u 'unchanged'
        $phrase = 'held back loaders stay where they are (on their current source)'
        if (-not (@($r.Shown) | Where-Object { $_.Contains($phrase) })) { throw 'plan does not say where held back loaders stay' }
        $help = Get-ScriptHelpText
        if (-not $help.Contains($phrase)) { throw 'help does not say where held back loaders stay' }
    }

    Invoke-Case '29 the action must run %DataLoaderPlatform%\<Loader>.cmd: D:\Other\OPIS.cmd is held back' {
        Initialize-FakeWorld -Loaders @(
            @{ Name = 'OPIS'; Id = 1; Source = 1; TaskName = '\DLP\OPIS'; Task = @{ Enabled = $true; Actions = @(@{ Command = 'cmd.exe'; Arguments = '/C "D:\Other\OPIS.cmd"' }) } },
            @{ Name = 'Alpha'; Id = 2; Source = 1; TaskName = '\DLP\Alpha'; Task = @{ Enabled = $true; Actions = @(@{ Command = 'cmd.exe'; Arguments = '/C "%dataloaderplatform%\ALPHA.CMD"' }) } }
        )
        $r = Invoke-Switch -Mode DryRun
        Assert-Equal 'OPIS=action does not run %DataLoaderPlatform%\OPIS.cmd: cmd.exe /C "D:\Other\OPIS.cmd"' (Get-HeldBackText $r.Plan) 'held back'
        Assert-Equal 'Alpha.Flip,Alpha.Disable' (Get-StepText $r.Plan) 'case-insensitive match still eligible'
    }

    Invoke-Case '30 rollback of a source-2 loader whose task is missing: held back on the dispatcher, never unflipped' {
        Initialize-FakeWorld -Loaders @(
            @{ Name = 'Alpha'; Id = 1; Source = 2; TaskName = '\DLP\Alpha'; Task = $null }
        )
        $script:Fake.ConfirmWith = 'ROLLBACK'
        $r = Invoke-Switch -Mode Rollback
        Assert-Equal 0 $r.ExitCode 'exit code'
        Assert-Equal 'Alpha=task not found: left on the dispatcher; recreate the task first' (Get-HeldBackText $r.Plan) 'held back'
        Assert-Equal 0 @(Get-FakeWrites).Count 'writes'
        Assert-Equal 2 (Get-FakeRow 'Alpha').ScheduleSourceId 'Alpha source'
    }

    Invoke-Case '31 rollback fails early: an UNREACHED source-2 loader whose task was enabled at the start is named' {
        Initialize-FakeWorld -Loaders @(
            @{ Name = 'Alpha'; Id = 1; Source = 2; TaskName = '\DLP\Alpha'; Task = @{ Enabled = $false; Actions = @((New-FakeAction 'Alpha')) } },
            @{ Name = 'Bravo'; Id = 2; Source = 2; TaskName = '\DLP\Bravo'; Task = @{ Enabled = $true;  Actions = @((New-FakeAction 'Bravo')) } }
        )
        $script:Fake.ConfirmWith = 'ROLLBACK'
        $script:Fake.FailChangeFor = '\DLP\Alpha'
        $r = Invoke-Switch -Mode Rollback
        Assert-Equal 1 $r.ExitCode 'exit code'
        Assert-Equal 'Bravo' (@($r.Run.HalfDone) -join ',') 'half-done loaders'
    }

    Invoke-Case '32 a Disable-only step re-reads the source first: flipped back to 1 since the plan, the Disable is not run' {
        Initialize-FakeWorld -Loaders @(
            @{ Name = 'Alpha'; Id = 1; Source = 2; TaskName = '\DLP\Alpha'; Task = @{ Enabled = $true; Actions = @((New-FakeAction 'Alpha')) } }
        )
        $script:Fake.ConfirmWith = 'APPLY'
        $script:Fake.OnConfirm = { (Get-FakeRow 'Alpha').ScheduleSourceId = 1 }
        $r = Invoke-Switch -Mode Apply
        Assert-Equal 1 $r.ExitCode 'exit code'
        Assert-Equal 'Alpha.Disable' (Get-StepText $r.Plan) 'planned steps'
        if ($script:Fake.Calls -contains 'WRITE schtasks /disable \DLP\Alpha') { throw 'disabled a loader that is back on source 1' }
        if ($r.Run.Error -notmatch 'Alpha.*no longer on source 2') { throw "unexpected error: $($r.Run.Error)" }
        Assert-Equal 0 @($r.Run.HalfDone).Count 'half-done loaders'
        Assert-Equal $true $script:Fake.Tasks['\DLP\Alpha'].Enabled 'Alpha task enabled'
    }

    Invoke-Case '33 a step that THREW (outcome unknown) names its loader as possibly on both' {
        Initialize-StandardWorld
        $script:Fake.ConfirmWith = 'APPLY'
        $script:Fake.ThrowSqlFor = 2
        $r = Invoke-Switch -Mode Apply
        Assert-Equal 1 $r.ExitCode 'flip: exit code'
        Assert-Equal 'Bravo' (@($r.Run.Possible) -join ',') 'flip: possibly-both loaders'
        if ((@($r.Run.Messages) -join "`n") -notmatch 'Bravo is possibly on both the dispatcher and its task; see State now') { throw "flip: Bravo not named: $(@($r.Run.Messages) -join ' ')" }
        Assert-Equal 0 @($r.Run.HalfDone).Count 'flip: half-done loaders'

        Initialize-FakeWorld -Loaders @(
            @{ Name = 'Alpha'; Id = 1; Source = 2; TaskName = '\DLP\Alpha'; Task = @{ Enabled = $false; Actions = @((New-FakeAction 'Alpha')) } }
        )
        $script:Fake.ConfirmWith = 'ROLLBACK'
        $script:Fake.OnConfirm = { $script:Fake.QueryErrorFor = '\DLP\Alpha' }   # the read-back after /enable throws
        $r2 = Invoke-Switch -Mode Rollback
        Assert-Equal 1 $r2.ExitCode 'enable: exit code'
        Assert-Equal 'Alpha' (@($r2.Run.Possible) -join ',') 'enable: possibly-both loaders'
        Assert-Equal 0 @(Get-FakeWrites | Where-Object { $_ -like 'WRITE sql*' }).Count 'enable: SQL writes'
    }

    Invoke-Case '34 the task root check is case-sensitive (name and namespace)' {
        foreach ($raw in @(
                '<?xml version="1.0"?><task xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task"><Settings><Enabled>false</Enabled></Settings></task>',
                '<?xml version="1.0"?><Task xmlns="HTTP://SCHEMAS.MICROSOFT.COM/WINDOWS/2004/02/MIT/TASK"><Settings><Enabled>false</Enabled></Settings></Task>')) {
            Initialize-FakeWorld -Loaders @(
                @{ Name = 'Alpha'; Id = 1; Source = 2; TaskName = '\DLP\Alpha'; Task = @{ Enabled = $false; RawXml = $raw; Actions = @() } }
            )
            Assert-Throws { Invoke-Switch -Mode DryRun } 'Alpha.*not a Task Scheduler' "root $raw"
        }
    }

    Invoke-Case '35 Apply: a held-back loader on source 2 whose task is still enabled gets the "on source 2 AND enabled" note' {
        Initialize-FakeWorld -Loaders @(
            @{ Name = 'Alpha'; Id = 1; Source = 2; IsEnabled = $false; TaskName = '\DLP\Alpha'; Task = @{ Enabled = $true; Actions = @((New-FakeAction 'Alpha')) } },
            @{ Name = 'Bravo'; Id = 2; Source = 2; TaskName = '\DLP\Bravo'; Task = @{ Enabled = $true; Actions = @(@{ Command = 'cmd.exe'; Arguments = '/C "D:\Other\Bravo.cmd"' }) } },
            @{ Name = 'Charlie'; Id = 3; Source = 1; IsEnabled = $false; TaskName = '\DLP\Charlie'; Task = @{ Enabled = $true; Actions = @((New-FakeAction 'Charlie')) } }
        )
        $r = Invoke-Switch -Mode DryRun
        Assert-Equal 3 @($r.Plan.HeldBack).Count 'held back'
        $notes = @($r.Plan.Notes) -join "`n"
        foreach ($l in 'Alpha', 'Bravo') { if (-not $notes.Contains("$l is on source 2 AND its task is enabled today")) { throw "no note for ${l}: $notes" } }
        if ($notes.Contains('Charlie is on source 2')) { throw 'source-1 Charlie wrongly noted' }
    }

    Invoke-Case '36 Apply: a source-1 row with no TaskName is held back with that reason' {
        Initialize-FakeWorld -Loaders @(
            @{ Name = 'Alpha'; Id = 1; Source = 1; TaskName = ''; Task = $null }
        )
        $r = Invoke-Switch -Mode DryRun
        Assert-Equal 'Alpha=no TaskName in core.LoaderSchedule' (Get-HeldBackText $r.Plan) 'held back'
    }

    Invoke-Case '37 help: a task read problem stops the whole run; -Rollback -Loader <X> is the workaround' {
        $help = Get-ScriptHelpText
        if (-not $help.Contains('-Rollback -Loader <X> is the per-loader workaround')) { throw 'help line missing' }
    }

    Write-Host ''
    foreach ($line in $results) {
        $color = 'Green'; if ($line -like '  FAIL*') { $color = 'Red' }
        Write-Host $line -ForegroundColor $color
    }
    Write-Host ''
    $color = 'Green'; if ($script:selfTestFail -gt 0) { $color = 'Red' }
    Write-Host ("{0} passed, {1} failed" -f $script:selfTestPass, $script:selfTestFail) -ForegroundColor $color
    if ($script:selfTestFail -gt 0) { return 1 }
    return 0
}

# =========================================================================================
# Entry point
# =========================================================================================
if ($SelfTest) {
    exit (Invoke-SelfTest)
}

if ($Apply -and $Rollback) { Fail '-Apply and -Rollback cannot be combined.' }
if ($DryRun -and ($Apply -or $Rollback)) {
    Fail '-DryRun cannot be combined with -Apply or -Rollback. To preview a rollback, run -Rollback and read the plan it prints before the confirmation prompt.'
}
$mode = 'DryRun'
if ($Apply) { $mode = 'Apply' } elseif ($Rollback) { $mode = 'Rollback' }

Write-Host ''
Write-Host '=========================================================' -ForegroundColor White
Write-Host ' Switch loaders between Task Scheduler and the dispatcher' -ForegroundColor White
Write-Host "   SQL        : $SqlServer / $Database"
Write-Host "   tasks on   : $TaskHost"
$scope = 'all loaders'; if ($Loader) { $scope = $Loader }
Write-Host "   loaders    : $scope"
if ($mode -eq 'DryRun') { Write-Host '   MODE       : DRY RUN (reads only; nothing will be changed)' -ForegroundColor Yellow }
else { Write-Host "   MODE       : $($mode.ToUpper())" -ForegroundColor Yellow }
if ($Force) { Write-Host '   -Force     : NO typed confirmation, Apply preflight NOT enforced' -ForegroundColor Red }
Write-Host '=========================================================' -ForegroundColor White

$result = $null
try {
    $result = Invoke-Switch -Mode $mode -LoaderFilter $Loader -Force:$Force
} catch {
    Fail $_.Exception.Message
}
exit $result.ExitCode
