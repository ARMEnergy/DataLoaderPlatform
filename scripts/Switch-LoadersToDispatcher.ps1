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

    Held back (Apply only; stays on source 1 and is listed with the reason): a loader
    whose task is missing, has more than one action, or whose action does not run
    <Loader>.cmd. A redirect after the .cmd (\DLP\Storm Vista) is eligible and is
    reported as a note. \DLP\Watchdog and \DLP\Dispatcher are never touched, even if a
    schedule row names one.

    Idempotent: re-running -Apply skips loaders already on source 2 with their task
    disabled, and a loader on source 2 whose task is still enabled only gets the
    disable. -Rollback likewise. On the first failed step the run stops, prints every
    step done so far and the failed one, names any loader left with BOTH the dispatcher
    and its task able to start it, and exits 1.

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

$script:RecentPassSql = 'SELECT CASE WHEN MAX(CompletedAt) >= DATEADD(MINUTE, -15, SYSDATETIMEOFFSET()) THEN 1 ELSE 0 END AS Recent FROM core.DispatcherPass;'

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
    $out = & schtasks.exe @Arguments 2>&1 | ForEach-Object { "$_" } | Out-String
    @{ ExitCode = $LASTEXITCODE; Output = $out }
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
        if ($output -match 'cannot find|does not exist') { return $missing }
        throw ("schtasks /query for '{0}' failed (exit {1}): {2}" -f $TaskName, $r.ExitCode, $output.Trim())
    }
    $start = $output.IndexOf('<')
    if ($start -lt 0) { throw "schtasks /query for '$TaskName' returned no XML: $($output.Trim())" }
    $xml = New-Object System.Xml.XmlDocument
    $xml.LoadXml($output.Substring($start).Trim())
    $ns = New-Object System.Xml.XmlNamespaceManager $xml.NameTable
    $ns.AddNamespace('t', 'http://schemas.microsoft.com/windows/2004/02/mit/task')

    $enabled = $true   # an absent Settings/Enabled means enabled
    $enabledNode = $xml.SelectSingleNode('/t:Task/t:Settings/t:Enabled', $ns)
    if ($null -ne $enabledNode -and $enabledNode.InnerText.Trim() -eq 'false') { $enabled = $false }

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
    # "\<Loader>.cmd" not followed by another name character; IgnoreCase at the call site.
    '\\' + [regex]::Escape($LoaderName) + '\.cmd(?![A-Za-z0-9_])'
}

# 3. Why a loader cannot move (Apply), or $null when it can.
function Get-HoldBackReason {
    param([string] $LoaderName, [hashtable] $TaskState)
    if (-not $TaskState.Exists) { return 'task not found' }
    $actions = @($TaskState.Actions)
    if ($actions.Count -ne 1) { return ('{0} actions (only {1}.cmd can move)' -f $actions.Count, $LoaderName) }
    $action = [string]$actions[0]
    if (-not [regex]::IsMatch($action, (Get-LauncherPattern $LoaderName), 'IgnoreCase')) {
        return ('action does not run {0}.cmd: {1}' -f $LoaderName, $action)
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

function New-TaskStep {
    param([string] $Kind, $Row)
    $flag = '/disable'; if ($Kind -eq 'Enable') { $flag = '/enable' }
    @{
        Loader = [string]$Row.LoaderName; LoaderId = [int]$Row.LoaderId; TaskName = [string]$Row.TaskName; Kind = $Kind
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
        if (-not [bool]$row.IsEnabled) {
            $notes.Add("${name}: core.LoaderSchedule.IsEnabled = 0, so the dispatcher will not start it whatever its source")
        }

        if ($Mode -eq 'Apply') {
            $reason = Get-HoldBackReason -LoaderName $name -TaskState $state
            if ($reason) { $heldBack.Add(@{ Loader = $name; Reason = $reason }); continue }
            $note = Get-ActionNote -LoaderName $name -TaskState $state
            if ($note) { $notes.Add("${name}: $note") }
            $before = $steps.Count
            if ($src -eq 1) { $steps.Add((New-SqlStep -Kind 'Flip' -Row $row -From 1 -To 2)) }
            if ($state.Enabled) { $steps.Add((New-TaskStep -Kind 'Disable' -Row $row)) }
            if ($steps.Count -eq $before) { $unchanged.Add(@{ Loader = $name; Reason = 'already switched (source 2, task disabled)' }) }
        } else {
            # Rollback restores what Apply changed, so hold-back rules do not apply.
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
                $notes.Add("${name}: task $task not found; its source is flipped back anyway, so nothing starts it until the task is re-created")
            } elseif (-not $state.Enabled) {
                $steps.Add((New-TaskStep -Kind 'Enable' -Row $row))
            }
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
#    Returns @{ Success; Done = @(display); Failed; Error; HalfDone = @(loader); Messages = @(string) }
function Invoke-SwitchPlan {
    param([object[]] $Steps, [string] $Mode)
    $done = New-Object System.Collections.Generic.List[object]
    foreach ($step in @($Steps)) {
        $err = $null
        try {
            if ($step.Kind -eq 'Flip' -or $step.Kind -eq 'Unflip') {
                $n = & $script:InvokeSqlNonQuery $step.Sql $step.Parameters
                $n = [int](@($n)[-1])
                if ($n -ne 1) { throw "expected 1 row affected, got $n (changed elsewhere?)" }
            } else {
                $r = & $script:InvokeSchtasks $step.Arguments
                if ($r.ExitCode -ne 0) { throw ("schtasks exited {0}: {1}" -f $r.ExitCode, ([string]$r.Output).Trim()) }
                $want = ($step.Kind -eq 'Enable')
                $after = Get-TaskState -TaskName $step.TaskName
                $wantText = 'disabled'; if ($want) { $wantText = 'enabled' }
                if (-not $after.Exists -or [bool]$after.Enabled -ne $want) { throw "schtasks exited 0 but $($step.TaskName) is not $wantText when read back" }
            }
        } catch {
            $err = $_.Exception.Message
        }
        if ($null -ne $err) {
            $messages = New-Object System.Collections.Generic.List[string]
            $halfDone = New-Object System.Collections.Generic.List[string]
            foreach ($l in @($Steps | ForEach-Object { $_.Loader } | Select-Object -Unique)) {
                $doneKinds = @($done | Where-Object { $_.Loader -eq $l } | ForEach-Object { $_.Kind })
                $planKinds = @($Steps | Where-Object { $_.Loader -eq $l } | ForEach-Object { $_.Kind })
                if ($doneKinds -contains 'Flip' -and $planKinds -contains 'Disable' -and $doneKinds -notcontains 'Disable') {
                    $halfDone.Add($l)
                    $messages.Add("$l is on the dispatcher AND its task is still enabled; both may start it, the loader lock prevents a double run. Re-run -Apply to finish, or -Rollback -Loader $l.")
                }
                if ($doneKinds -contains 'Enable' -and $planKinds -contains 'Unflip' -and $doneKinds -notcontains 'Unflip') {
                    $halfDone.Add($l)
                    $messages.Add("$l has its task enabled AND is still on the dispatcher; both may start it, the loader lock prevents a double run. Re-run -Rollback to finish, or -Apply -Loader $l.")
                }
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
                HalfDone = $halfDone.ToArray(); Messages = $messages.ToArray()
            }
        }
        $done.Add($step)
        Write-Ok ('done  {0,-20} {1,-8} {2}' -f $step.Loader, $step.Kind, $step.Display)
    }
    [pscustomobject]@{ Success = $true; Done = @($done | ForEach-Object { $_.Display }); Failed = $null; Error = $null; HalfDone = @(); Messages = @() }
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
    foreach ($row in $rows) {
        $taskText = 'no task name'
        if ($row.TaskName) {
            $st = $states[[string]$row.TaskName]
            $taskText = 'task missing'
            if ($st.Exists) { $taskText = 'task disabled'; if ($st.Enabled) { $taskText = 'task ENABLED' } }
        }
        $srcText = 'Task Scheduler'; if ([int]$row.ScheduleSourceId -eq 2) { $srcText = 'dispatcher' }
        Write-Host ('  {0,-20} source {1} ({2,-14}) {3,-28} {4}' -f $row.LoaderName, $row.ScheduleSourceId, $srcText, $row.TaskName, $taskText)
    }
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
    $result = [pscustomobject]@{ ExitCode = 1; Plan = $null; Shown = @(); Problems = @(); Run = $null }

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
    try { Show-FinalState -LoaderFilter $LoaderFilter } catch { Write-Warn2 "could not re-read the final state: $($_.Exception.Message)" }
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
function New-FakeTaskXml {
    param([hashtable] $Task)
    $enabled = 'true'; if (-not $Task.Enabled) { $enabled = 'false' }
    $sb = New-Object System.Text.StringBuilder
    [void]$sb.AppendLine('<?xml version="1.0" encoding="UTF-16"?>')
    [void]$sb.AppendLine('')
    [void]$sb.AppendLine('<Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">')
    [void]$sb.AppendLine("  <Settings><MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy><Enabled>$enabled</Enabled></Settings>")
    [void]$sb.AppendLine('  <Actions Context="Author">')
    foreach ($a in @($Task.Actions)) {
        [void]$sb.AppendLine(('    <Exec><Command>{0}</Command><Arguments>{1}</Arguments></Exec>' -f
            [System.Security.SecurityElement]::Escape($a.Command), [System.Security.SecurityElement]::Escape($a.Arguments)))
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
        $rows.Add(@{ LoaderName = $l.Name; LoaderId = [int]$l.Id; ScheduleSourceId = [int]$l.Source; TaskName = $l.TaskName; IsEnabled = $true })
        if ($l.Task) { $tasks[$l.TaskName] = @{ Enabled = [bool]$l.Task.Enabled; Actions = @($l.Task.Actions) } }
    }
    $tasks['\DLP\Dispatcher'] = @{ Enabled = $true; Actions = @(@{ Command = 'cmd.exe'; Arguments = '/C "%DataLoaderPlatform%\Dispatcher.cmd"' }) }
    $tasks['\DLP\Watchdog']   = @{ Enabled = $true; Actions = @(@{ Command = 'cmd.exe'; Arguments = '/C "%DataLoaderPlatform%\Watchdog.cmd"' }) }

    $script:Fake = @{
        Rows           = $rows
        Tasks          = $tasks
        Calls          = New-Object System.Collections.Generic.List[string]
        RecentPass     = 1
        FailChangeFor  = $null     # task name whose schtasks /change exits 1
        ZeroRowsFor    = $null     # LoaderId whose UPDATE affects 0 rows
        ConfirmWith    = $null     # what the fake operator types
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
        if ($script:Fake.ZeroRowsFor -eq $Parameters['@LoaderId']) { return 0 }
        $n = 0
        foreach ($r in $script:Fake.Rows) {
            if ($r.LoaderId -eq $Parameters['@LoaderId'] -and $r.ScheduleSourceId -eq $Parameters['@From']) { $r.ScheduleSourceId = [int]$Parameters['@To']; $n++ }
        }
        return $n
    }
    $script:InvokeSchtasks = {
        param([string[]] $Arguments)
        $tn = $Arguments[[array]::IndexOf($Arguments, '/tn') + 1]
        if ($Arguments[0] -eq '/query') {
            $script:Fake.Calls.Add("READ schtasks /query $tn")
            if (-not $script:Fake.Tasks.ContainsKey($tn)) { return @{ ExitCode = 1; Output = "ERROR: The system cannot find the file specified.`r`n" } }
            return @{ ExitCode = 0; Output = (New-FakeTaskXml -Task $script:Fake.Tasks[$tn]) }
        }
        if ($Arguments[0] -eq '/change') {
            $flag = $Arguments[$Arguments.Count - 1]
            $script:Fake.Calls.Add("WRITE schtasks $flag $tn")
            if ($script:Fake.FailChangeFor -eq $tn) { return @{ ExitCode = 1; Output = "ERROR: Access is denied.`r`n" } }
            if (-not $script:Fake.Tasks.ContainsKey($tn)) { return @{ ExitCode = 1; Output = "ERROR: The system cannot find the file specified.`r`n" } }
            $script:Fake.Tasks[$tn].Enabled = ($flag -eq '/enable')
            return @{ ExitCode = 0; Output = "SUCCESS: The parameters of scheduled task `"$tn`" have been changed.`r`n" }
        }
        throw "fake: unexpected schtasks call: $($Arguments -join ' ')"
    }
    $script:ReadConfirmation = {
        param([string] $Prompt)
        $script:Fake.Calls.Add('CONFIRM')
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
            @{ Name = 'E'; Id = 5; Source = 1; TaskName = '\DLP\E'; Task = @{ Enabled = $false; Actions = @((New-FakeAction 'E')) } }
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
