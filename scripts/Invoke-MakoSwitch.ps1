<#
.SYNOPSIS
    Runs one loader's Mako cutover scripts (API_Loader absorption) in order, one phase at a time.

.DESCRIPTION
    🔒 Every step is a PRODUCTION WRITE to ARMH-OPSDB01 (owner only), except -Plan and -Validate,
    which only read.

    It does what you would do in SSMS, script by script, with these differences:
      * Steps run in the order the scripts' own ORDER headers give. A step whose completion marker
        is already in the catalog is skipped. These are the markers the switch scripts' guards read.
        A step without a marker always runs; every script is re-runnable.
      * A step outside its time window (Central) is refused, unless -IgnoreWindow.
      * It stops at the FIRST error. SSMS keeps compiling the remaining batches after a script
        refuses (SET NOEXEC ON) and prints "Invalid column name" noise; the runner does not.
      * A step that must be repeated later stops the run with exit code 2 and says when to re-run.
        This covers a multi-night build, a catch-up whose budget ran out, and ERCOT's three-stage
        legacy stop. Re-running the same phase resumes: finished steps are skipped by their markers.
      * Settings the headers tell you to edit are passed with -Set instead of editing the file.
        The runner substitutes the DECLARE default, and refuses if the declaration is not found
        exactly once.
      * The SoCalGas / PGE checksums of the other module's rows are taken and compared for you.
    Every message, error and result set goes to the console and to a log file.

    Session settings match SSMS (ANSI_NULLS, QUOTED_IDENTIFIER, ANSI_PADDING, ANSI_WARNINGS,
    ARITHABORT, CONCAT_NULL_YIELDS_NULL ON; NUMERIC_ROUNDABORT OFF). Procs and views are therefore
    created exactly as from SSMS. Each script runs whole on its own connection, as in an SSMS window.

    To stop a long step, close the PowerShell window. The connection drops and SQL Server rolls back
    the open transaction. Every long script commits in small units and resumes on re-run.

.PARAMETER Loader
    Eurostat, TCEnergy, SoCalGas, PGE, Gaslytics or ERCOT.

.PARAMETER Phase
    The phase to run. -Plan lists them.

.PARAMETER Plan
    Read-only: prints the phases and steps, each step's completion status and window status.

.PARAMETER Validate
    Read-only self-check of the loader's plan. Every file must exist. Every setting's DECLARE must
    be found exactly once. Every completion query must run on the server.

.PARAMETER Set
    Settings, e.g. -Set @{ IncludeGpMmcf = 1 } or -Set @{ Confirm = 'DROP Eurostat legacy staging and procs' }.
    Text values are quoted for you; numbers are passed as they are.

.PARAMETER From
    Start at this step id.

.PARAMETER IgnoreWindow
    Run a step outside its time window (owner judgement).

.PARAMETER Force
    Skip the confirmation prompt.

.PARAMETER SelfTest
    Tests the runner itself: script execution, batch splitting, settings, stop-at-first-error,
    session options, re-run detection, windows and value quoting. It uses throwaway scripts that
    touch only #temp objects in tempdb, against ARMH-DEVDB01 by default. It refuses ARMH-OPSDB01.

.EXAMPLE
    .\scripts\Invoke-MakoSwitch.ps1 -Loader Eurostat -Plan
    .\scripts\Invoke-MakoSwitch.ps1 -Loader Eurostat -Phase Prepare
    .\scripts\Invoke-MakoSwitch.ps1 -Loader TCEnergy -Phase Switch -Set @{ IncludeGpMmcf = 0 }
    .\scripts\Invoke-MakoSwitch.ps1 -Loader ERCOT -Validate

.PARAMETER Rerun
    Step ids to run even though their completion marker is present (e.g. a 005 merge script that
    changed after it was first deployed, or EH5a's final pass on a second switch attempt).

.NOTES
    Exit codes:
      0  phase complete
      1  a step failed (or left a transaction open, or its completion check could not run)
      2  stopped: re-run later - not finished yet, or outside its window (the message says when)
      3  review needed before going on
      4  refused before anything ran (confirmation, settings, unknown phase or step)
#>
[CmdletBinding()]
param(
    [ValidateSet('Eurostat', 'TCEnergy', 'SoCalGas', 'PGE', 'Gaslytics', 'ERCOT')]
    [string] $Loader,
    [string] $Phase,
    [switch] $Plan,
    [switch] $Validate,
    [switch] $SelfTest,
    [hashtable] $Set = @{},
    [string[]] $Rerun = @(),
    [string] $From,
    [switch] $IgnoreWindow,
    [switch] $Force,
    [string] $Server = 'ARMH-OPSDB01',
    [string] $LogDir = (Join-Path $PSScriptRoot '..\scratchpad\mako-switch-logs')
)

Set-StrictMode -Version 2.0
$ErrorActionPreference = 'Stop'
$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path

$Plans = @{}
. (Join-Path $PSScriptRoot 'Invoke-MakoSwitch.Plans.ps1')

# =====================================================================================
# Helpers
# =====================================================================================
$script:LogPath = $null
$script:BatchStart = 1
$script:Auto = @{}   # per-step values the runner derives (a budget bounded by the window)

function Write-Log([string] $Text, [string] $Color = '') {
    $line = '{0}  {1}' -f (Get-Date -Format 'HH:mm:ss'), $Text
    if ($Color) { Write-Host $line -ForegroundColor $Color } else { Write-Host $line }
    if ($script:LogPath) { Add-Content -LiteralPath $script:LogPath -Value $line -Encoding UTF8 }
}

function Get-Opt($Map, [string] $Key) { if ($Map -is [hashtable] -and $Map.ContainsKey($Key)) { return $Map[$Key] } return $null }

function Get-CentralNow {
    $tz = [TimeZoneInfo]::FindSystemTimeZoneById('Central Standard Time')
    return [TimeZoneInfo]::ConvertTimeFromUtc([DateTime]::UtcNow, $tz)
}

function Test-Window([string] $Spec, [DateTime] $Now) {
    # $null when allowed, else the reason.
    if (-not $Spec) { return $null }
    $t = $Now.TimeOfDay
    foreach ($part in ($Spec -split ';')) {
        $p = $part.Trim()
        if ($p -eq '') { continue }
        if ($p -eq 'Weekday') {
            if ($Now.DayOfWeek -in 'Saturday', 'Sunday') { return 'weekdays only' }
            continue
        }
        $m = [regex]::Match($p, '^(Only|Avoid)\s+(\d{2}:\d{2})-(\d{2}:\d{2})$')
        if ($m.Success) {
            $a = [TimeSpan]::Parse($m.Groups[2].Value); $b = [TimeSpan]::Parse($m.Groups[3].Value)
            $inside = if ($a -le $b) { $t -ge $a -and $t -le $b } else { $t -ge $a -or $t -le $b }
            if ($m.Groups[1].Value -eq 'Only' -and -not $inside) { return "only $($m.Groups[2].Value)-$($m.Groups[3].Value) Central" }
            if ($m.Groups[1].Value -eq 'Avoid' -and $inside) { return "not $($m.Groups[2].Value)-$($m.Groups[3].Value) Central" }
            continue
        }
        $m = [regex]::Match($p, '^After\s+(\d{2}:\d{2})$')
        if ($m.Success) {
            if ($t -lt [TimeSpan]::Parse($m.Groups[1].Value)) { return "only after $($m.Groups[1].Value) Central" }
            continue
        }
        throw "Bad window spec '$p'."
    }
    return $null
}

function New-Connection([string] $Database = 'master') {
    $cn = New-Object System.Data.SqlClient.SqlConnection "Server=$Server;Database=$Database;Integrated Security=SSPI;Application Name=Invoke-MakoSwitch;Pooling=false"
    $cn.Open()
    return $cn
}

function Format-SqlValue($Value) {
    if ($null -eq $Value) { return 'NULL' }
    if ($Value -is [bool]) { return $(if ($Value) { '1' } else { '0' }) }
    if ($Value -is [datetime]) { return "N'" + $Value.ToString('yyyy-MM-ddTHH:mm:ss') + "'" }
    if ($Value -is [int] -or $Value -is [long] -or $Value -is [decimal] -or $Value -is [double]) { return [string]$Value }
    $s = [string]$Value
    if ($s -match '^(?i)NULL$') { return 'NULL' }
    if ($s -match '^-?\d+(\.\d+)?$') { return $s }
    return "N'" + $s.Replace("'", "''") + "'"
}

function Get-Value($Step, [string] $Name) {
    $fixed = Get-Opt $Step 'Fixed'
    if ($fixed -and $fixed.ContainsKey($Name)) { return @{ Found = $true; Value = $fixed[$Name]; Fixed = $true } }
    if ($Set.ContainsKey($Name)) { return @{ Found = $true; Value = $Set[$Name]; Fixed = $false } }
    if ($script:Auto.ContainsKey($Name)) { return @{ Found = $true; Value = $script:Auto[$Name]; Fixed = $false } }
    return @{ Found = $false }
}

function Expand-Tokens([string] $Sql) {
    return [regex]::Replace($Sql, '\{\{(\w+)\}\}', { param($m)
        $n = $m.Groups[1].Value
        if ($Set.ContainsKey($n)) { Format-SqlValue $Set[$n] } else { '0' } })
}

function Invoke-ReadScalar([string] $Sql, [string] $Database = 'Mako') {
    if ($Sql -match '(?i)\b(insert|update|delete|merge|drop|alter|create|truncate|exec|execute|grant|revoke|deny)\b') {
        throw "A completion / checksum query must be read-only: $Sql"
    }
    $cn = New-Connection $Database
    try {
        $c = $cn.CreateCommand(); $c.CommandText = $Sql; $c.CommandTimeout = 600
        return $c.ExecuteScalar()
    }
    finally { $cn.Close() }
}

# $true / $false, or $null when the query could not run (e.g. a column a later step adds).
# -Key PostDone reads the step's after-run check when it has one (else its Done).
function Test-Done($Step, [switch] $Throw, [string] $Key = 'Done') {
    $q = Get-Opt $Step $Key
    if (-not $q -and $Key -ne 'Done') { $q = Get-Opt $Step 'Done' }
    if (-not $q) { return $false }
    try {
        $v = Invoke-ReadScalar (Expand-Tokens $q)
        return ($null -ne $v -and $v -isnot [DBNull] -and [int]$v -eq 1)
    }
    catch [System.Data.SqlClient.SqlException] {
        if ($Throw) { throw }
        return $null
    }
}

# Batches keep the file's own bytes and line endings (a proc is stored exactly as from the file).
function Split-Batches([string] $Text) {
    $lines = [regex]::Split($Text, '(?<=\n)')
    $out = New-Object System.Collections.Generic.List[object]
    $cur = New-Object System.Text.StringBuilder
    $start = 1
    for ($i = 0; $i -lt $lines.Length; $i++) {
        if ($lines[$i] -match '^\s*GO\s*(--.*)?\r?\n?$') {
            $out.Add([pscustomobject]@{ StartLine = $start; Text = $cur.ToString() })
            [void]$cur.Clear(); $start = $i + 2
        }
        else { [void]$cur.Append($lines[$i]) }
    }
    if ($cur.Length -gt 0) { $out.Add([pscustomobject]@{ StartLine = $start; Text = $cur.ToString() }) }
    return $out
}

# Minutes from now to the end of a window ('Only a-b' -> b; 'Avoid a-b' -> a), or $null.
function Get-MinutesLeft([string] $Spec, [DateTime] $Now) {
    foreach ($part in ($Spec -split ';')) {
        $m = [regex]::Match($part.Trim(), '^(Only|Avoid)\s+(\d{2}:\d{2})-(\d{2}:\d{2})$')
        if (-not $m.Success) { continue }
        $end = [TimeSpan]::Parse($(if ($m.Groups[1].Value -eq 'Only') { $m.Groups[3].Value } else { $m.Groups[2].Value }))
        $left = ($end - $Now.TimeOfDay).TotalMinutes
        if ($left -lt 0) { $left += 1440 }
        return [int][Math]::Floor($left)
    }
    return $null
}

function Get-ScriptText($Step, [switch] $Quiet) {
    $path = if ([IO.Path]::IsPathRooted($Step.File)) { $Step.File } else { Join-Path $RepoRoot $Step.File }
    if (-not (Test-Path -LiteralPath $path)) { throw "Script not found: $($Step.File)" }
    $text = [IO.File]::ReadAllText($path)
    $settings = Get-Opt $Step 'Settings'
    if ($settings) {
        foreach ($name in $settings.Keys) {
            $v = Get-Value $Step $name
            if (-not $v.Found) { continue }
            $rx = $settings[$name]
            $n = ([regex]::Matches($text, $rx)).Count
            if ($n -ne 1) { throw "Setting @$name : its DECLARE was found $n times in $($Step.File) (expected 1); nothing ran." }
            $lit = Format-SqlValue $v.Value
            $text = [regex]::Replace($text, $rx, { param($m) $m.Groups['pre'].Value + $lit + $m.Groups['post'].Value })
            if (-not $Quiet) { Write-Log ("   setting @{0} = {1}{2}" -f $name, $lit, $(if ($v.Fixed) { ' (fixed for this step)' } else { '' })) 'Cyan' }
        }
    }
    return $text
}

function Invoke-SqlScript($Step) {
    $text = Get-ScriptText $Step
    $messages = New-Object System.Collections.Generic.List[string]
    $state = @{ Failed = $false; TranLeft = 0; Values = (New-Object System.Collections.Generic.List[string]) }
    $cn = New-Connection 'master'
    $cn.FireInfoMessageEventOnUserErrors = $true
    $cn.add_InfoMessage([System.Data.SqlClient.SqlInfoMessageEventHandler] {
        param($sender, $e)
        foreach ($err in $e.Errors) {
            if ($err.Class -ge 11) {
                $state.Failed = $true
                $t = 'Msg {0}, Level {1}, Line {2}: {3}' -f $err.Number, $err.Class, ($script:BatchStart + [Math]::Max($err.LineNumber, 1) - 1), $err.Message
                $messages.Add($t); Write-Log $t 'Red'
            }
            else { $messages.Add($err.Message); Write-Log $err.Message }
        }
    })
    try {
        $c = $cn.CreateCommand()
        $c.CommandText = 'SET ANSI_NULLS ON; SET QUOTED_IDENTIFIER ON; SET ANSI_PADDING ON; SET ANSI_WARNINGS ON; SET ARITHABORT ON; SET CONCAT_NULL_YIELDS_NULL ON; SET NUMERIC_ROUNDABORT OFF; SET IMPLICIT_TRANSACTIONS OFF;'
        [void]$c.ExecuteNonQuery()
        foreach ($b in (Split-Batches $text)) {
            if ($b.Text.Trim() -eq '') { continue }
            $script:BatchStart = $b.StartLine
            $c = $cn.CreateCommand(); $c.CommandText = $b.Text; $c.CommandTimeout = 0
            $r = $null
            try {
                $r = $c.ExecuteReader()
                do {
                    if ($r.FieldCount -gt 0) {
                        $rows = New-Object System.Collections.Generic.List[object]
                        while ($r.Read()) {
                            $o = [ordered]@{}
                            for ($i = 0; $i -lt $r.FieldCount; $i++) { $o[$r.GetName($i)] = $r.GetValue($i) }
                            $rows.Add([pscustomobject]$o)
                        }
                        if ($rows.Count -gt 0) {
                            $state.Values.Add([string]$rows[0].PSObject.Properties.Value[0])
                            $shown = ($rows | Select-Object -First 200 | Format-Table -AutoSize | Out-String -Width 400).TrimEnd()
                            foreach ($l in ($shown -split "`r?`n")) { Write-Log ('   | ' + $l) 'DarkGray' }
                            if ($rows.Count -gt 200) { Write-Log "   | ... $($rows.Count) rows in all" 'DarkGray' }
                        }
                    }
                } while ($r.NextResult())
            }
            catch [System.Data.SqlClient.SqlException] {
                $state.Failed = $true
                foreach ($err in $_.Exception.Errors) {
                    $t = 'Msg {0}, Level {1}, Line {2}: {3}' -f $err.Number, $err.Class, ($b.StartLine + [Math]::Max($err.LineNumber, 1) - 1), $err.Message
                    $messages.Add($t); Write-Log $t 'Red'
                }
            }
            catch {
                $state.Failed = $true
                $t = "Runner error in the batch starting at line $($b.StartLine): $($_.Exception.Message)"
                $messages.Add($t); Write-Log $t 'Red'
            }
            finally { if ($r) { $r.Dispose() } }
            if ($state.Failed) { Write-Log '   stopped at the first error; the rest of the script was NOT sent.' 'Red'; break }
        }
        if ($cn.State -eq 'Open') {
            try {
                $c = $cn.CreateCommand(); $c.CommandText = 'SELECT @@TRANCOUNT;'
                $tc = [int]$c.ExecuteScalar()
                $state.TranLeft = $tc
                if ($tc -gt 0) { Write-Log "   a transaction was left open ($tc); closing the connection rolls it back." 'Yellow' }
            }
            catch { $state.Failed = $true; Write-Log "   could not read @@TRANCOUNT: $($_.Exception.Message)" 'Red' }
        }
        else { $state.Failed = $true; Write-Log '   the connection was closed by the server.' 'Red' }
    }
    finally { $cn.Close() }
    return @{ Failed = $state.Failed; Messages = $messages.ToArray(); TranLeft = $state.TranLeft; Values = $state.Values.ToArray() }
}

function Get-ChecksumFile([string] $Key) {
    $dir = Join-Path $LogDir 'state'
    if (-not (Test-Path -LiteralPath $dir)) { New-Item -ItemType Directory -Path $dir | Out-Null }
    return (Join-Path $dir "$Key.checksum.txt")
}

function Get-Checksum([string] $SourceIds) {
    return [string](Invoke-ReadScalar "SELECT CONCAT(COUNT_BIG(*), N'|', CHECKSUM_AGG(BINARY_CHECKSUM(*))) FROM vendor.Operations_Forecast WHERE SourceId IN ($SourceIds);")
}

function Get-StepLabel($Step) { $f = Get-Opt $Step 'File'; if ($f) { return $f } return (Get-Opt $Step 'Text') }

# =====================================================================================
# Self-test (throwaway scripts in tempdb on a NON-production server)
# =====================================================================================
if ($SelfTest) {
    if (-not $PSBoundParameters.ContainsKey('Server')) { $Server = 'ARMH-DEVDB01' }
    if ($Server -match '(?i)OPSDB01') { Write-Host 'The self-test does not run against production.' -ForegroundColor Red; exit 4 }
    $tmp = Join-Path ([IO.Path]::GetTempPath()) ('mako-switch-selftest-' + [guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $tmp | Out-Null
    $script:LogPath = Join-Path $tmp 'selftest.log'
    $pass = 0; $fail = 0
    function Assert([bool] $Ok, [string] $What) {
        if ($Ok) { $script:pass++; Write-Host "  PASS  $What" -ForegroundColor Green }
        else { $script:fail++; Write-Host "  FAIL  $What" -ForegroundColor Red }
    }
    function New-TestScript([string] $Name, [string] $Body) { $p = Join-Path $tmp $Name; [IO.File]::WriteAllText($p, $Body); return $p }
    Write-Host "Self-test against $Server (tempdb, #temp objects only):"
    try {
        # 1. Batches, messages, result sets, session state across batches, session options, a setting.
        $f1 = New-TestScript 'ok.sql' (@(
            'USE [tempdb];', 'GO',
            "PRINT N'hello'; RAISERROR(N'progress %d', 0, 1, 5) WITH NOWAIT; SELECT 41 + 1 AS answer;", 'GO',
            'CREATE TABLE #t (i INT NOT NULL); INSERT INTO #t (i) VALUES (1), (2);', 'GO',
            'SELECT COUNT(*) AS n FROM #t;', '   go   ',
            "PRINT CONCAT(N'opts arith=', CAST(SESSIONPROPERTY('ARITHABORT') AS INT), N' qi=', CAST(SESSIONPROPERTY('QUOTED_IDENTIFIER') AS INT), N' nulls=', CAST(SESSIONPROPERTY('ANSI_NULLS') AS INT));", 'GO',
            'DECLARE @Other INT = 3,', "        @MaxMinutes        INT          = NULL,   -- a setting, laid out as in H2a", '        @Third INT = 4;', "PRINT CONCAT(N'mm=', ISNULL(@MaxMinutes, -1));", 'GO',
            "PRINT N'H2a V1 part: stopped at the 5-minute budget before 2025-01; re-run to resume.';"
        ) -join "`n")
        $step = @{ Id = 't1'; File = $f1; Settings = @{ MaxMinutes = (Decl '@MaxMinutes        INT          = ' 'NULL' ',') } }
        $Set = @{ MaxMinutes = 7 }
        $r = Invoke-SqlScript $step
        Assert (-not $r.Failed) 'a clean script does not fail'
        Assert ($r.Messages -contains 'hello' -and $r.Messages -contains 'progress 5') 'PRINT and RAISERROR WITH NOWAIT are captured'
        Assert ($r.Values -contains '42') 'result sets are read'
        Assert ($r.Values -contains '2') 'a #temp table survives across GO batches (one session)'
        Assert (@($r.Messages | Where-Object { $_ -eq 'opts arith=1 qi=1 nulls=1' }).Count -eq 1) 'session options match SSMS (ARITHABORT, QUOTED_IDENTIFIER, ANSI_NULLS ON)'
        Assert ($r.Messages -contains 'mm=7') 'a -Set value replaces the DECLARE default'
        Assert (@($r.Messages | Where-Object { $_ -match $Again.Budget }).Count -eq 1) 'the "stopped at the budget" message is recognised as re-run'
        Assert ($r.TranLeft -eq 0) 'no transaction left open'

        # 2. A refusal: stop at the first error, send nothing after it.
        $f2 = New-TestScript 'refuse.sql' (@(
            'USE [tempdb];', 'GO', "PRINT N'before';", 'GO',
            "RAISERROR(N'X refused, nothing changed: test', 16, 1); SET NOEXEC ON;", 'GO',
            "PRINT N'AFTER - must not be sent';", 'GO', 'SET NOEXEC OFF;'
        ) -join "`n")
        $r = Invoke-SqlScript @{ Id = 't2'; File = $f2 }
        Assert $r.Failed 'a severity-16 refusal fails the step'
        Assert (-not ($r.Messages -contains 'AFTER - must not be sent')) 'no batch after the first error is sent'
        Assert (@($r.Messages | Where-Object { $_ -match '^Msg 50000, Level 16, Line 5: X refused' }).Count -eq 1) 'the error is reported with its script line number'

        # 3. A transaction left open is detected (and rolled back by closing the connection).
        $f3 = New-TestScript 'tran.sql' (@('USE [tempdb];', 'GO', 'CREATE TABLE #u (i INT); BEGIN TRANSACTION; INSERT INTO #u VALUES (1);') -join "`n")
        $r = Invoke-SqlScript @{ Id = 't3'; File = $f3 }
        Assert ($r.TranLeft -eq 1) 'an open transaction is detected'

        # 4. A setting whose DECLARE is not found exactly once refuses before anything runs.
        $f4 = New-TestScript 'dup.sql' "DECLARE @MaxMinutes INT = NULL;`nGO`nDECLARE @MaxMinutes INT = NULL;"
        $threw = $false
        try { [void](Get-ScriptText @{ Id = 't4'; File = $f4; Settings = @{ MaxMinutes = (Decl 'DECLARE @MaxMinutes INT = ' 'NULL' ';') } } -Quiet) } catch { $threw = $true }
        Assert $threw 'a setting declared twice is refused'

        # 5. Value quoting, windows, tokens.
        Assert ((Format-SqlValue 1) -eq '1' -and (Format-SqlValue 'NULL') -eq 'NULL' -and (Format-SqlValue "it's") -eq "N'it''s'" -and (Format-SqlValue '2025-01-01') -eq "N'2025-01-01'") 'values are quoted correctly'
        $d = [DateTime]'2026-12-21 03:00'   # a Monday
        Assert ($null -eq (Test-Window 'Only 00:15-04:15' $d)) 'inside an Only window is allowed'
        Assert ($null -ne (Test-Window 'Only 00:15-04:15' $d.AddHours(2))) 'outside an Only window is refused'
        Assert ($null -ne (Test-Window 'Avoid 05:45-07:15' $d.AddHours(3))) 'inside an Avoid window is refused'
        Assert ($null -ne (Test-Window 'Weekday; After 16:00' ([DateTime]'2026-12-19 17:00'))) 'Weekday refuses a Saturday'
        Assert ($null -ne (Test-Window 'After 22:40' ([DateTime]'2026-12-21 22:39'))) 'After refuses a minute early'
        Assert ($null -eq (Test-Window 'Avoid 07:00-18:07' ([DateTime]'2026-12-21 23:30'))) 'an evening is outside a daytime Avoid window'
        $Set = @{ IncludeGpMmcf = 1 }
        Assert ((Expand-Tokens 'x {{IncludeGpMmcf}} y {{Other}}') -eq 'x 1 y 0') 'completion-query tokens expand'
        $bs = @(Split-Batches "CREATE PROCEDURE p AS`r`nSELECT 1;`r`nGO`r`nPRINT 2;")
        Assert ($bs.Count -eq 2 -and $bs[0].Text -ceq "CREATE PROCEDURE p AS`r`nSELECT 1;`r`n" -and $bs[1].Text -ceq 'PRINT 2;' -and $bs[1].StartLine -eq 4) 'batches keep the file''s own bytes and CRLF line endings'
        Assert ((Get-MinutesLeft 'Only 00:15-04:15' $d) -eq 75 -and (Get-MinutesLeft 'Avoid 07:00-18:00' ([DateTime]'2026-12-21 23:00')) -eq 480) 'minutes left in a window'
    }
    finally { Remove-Item -LiteralPath $tmp -Recurse -Force -ErrorAction SilentlyContinue }
    Write-Host ("{0} passed, {1} failed." -f $pass, $fail) -ForegroundColor $(if ($fail) { 'Red' } else { 'Green' })
    exit $(if ($fail) { 1 } else { 0 })
}

# =====================================================================================
# Main
# =====================================================================================
if (-not $Loader) { Write-Host 'Name a loader: -Loader Eurostat | TCEnergy | SoCalGas | PGE | Gaslytics | ERCOT' -ForegroundColor Red; exit 4 }
$loaderPlan = $Plans[$Loader]

if ($Validate) {
    $bad = 0
    Write-Host "$Loader - validating the plan against the scripts and $Server (read-only):"
    foreach ($ph in $loaderPlan.Phases) {
        foreach ($s in $ph.Steps) {
            $tag = '{0}/{1}' -f $ph.Name, $s.Id
            $f = Get-Opt $s 'File'
            if ($f) {
                $path = Join-Path $RepoRoot $f
                if (-not (Test-Path -LiteralPath $path)) { Write-Host "  FAIL $tag : file missing $f" -ForegroundColor Red; $bad++; continue }
                $text = [IO.File]::ReadAllText($path)
                $settings = Get-Opt $s 'Settings'
                if ($settings) {
                    foreach ($n in $settings.Keys) {
                        $c = ([regex]::Matches($text, $settings[$n])).Count
                        if ($c -ne 1) { Write-Host "  FAIL $tag : setting $n matches $c time(s)" -ForegroundColor Red; $bad++ }
                    }
                }
            }
            $checked = $false
            foreach ($key in 'Done', 'PostDone') {
                if (-not (Get-Opt $s $key)) { continue }
                $checked = $true
                try { $d = Test-Done $s -Throw -Key $key; Write-Host ("  ok   {0,-24} {1}={2}" -f $tag, $key, $d) }
                catch {
                    $msg = $_.Exception.Message
                    if ($msg -match 'Invalid (column|object) name') { Write-Host ("  note {0,-24} {1} cannot run until an earlier step creates what it reads: {2}" -f $tag, $key, $msg) -ForegroundColor Yellow }
                    else { Write-Host ("  FAIL {0,-24} {1} query: {2}" -f $tag, $key, $msg) -ForegroundColor Red; $bad++ }
                }
            }
            if (-not $checked) { Write-Host ("  ok   {0,-24} (no completion marker: always runs)" -f $tag) }
        }
    }
    if ($bad -gt 0) { Write-Host "$bad problem(s)." -ForegroundColor Red; exit 1 }
    Write-Host 'Plan valid.' -ForegroundColor Green
    exit 0
}

if ($Plan -or -not $Phase) {
    $now = Get-CentralNow
    Write-Host "$Loader - phases and steps (Central now $($now.ToString('yyyy-MM-dd HH:mm ddd'))):"
    foreach ($ph in $loaderPlan.Phases) {
        Write-Host ''
        Write-Host ("[{0}] {1}" -f $ph.Name, $ph.When) -ForegroundColor Cyan
        foreach ($s in $ph.Steps) {
            $kind = Get-Opt $s 'Kind'
            $done = '-'
            if (-not $kind -and (Get-Opt $s 'Done')) { $d = Test-Done $s; $done = if ($null -eq $d) { 'n/a' } elseif ($d) { 'done' } else { 'to do' } }
            $w = Get-Opt $s 'Window'
            $win = if ($w) { $why = Test-Window $w $now; if ($why) { "window: $why" } else { 'window: open now' } } else { '' }
            Write-Host ("  {0,-17} {1,-6} {2}  {3}" -f $s.Id, $done, (Get-StepLabel $s), $win)
        }
    }
    Write-Host ''
    Write-Host "Run a phase with: .\scripts\Invoke-MakoSwitch.ps1 -Loader $Loader -Phase <name>"
    exit 0
}

$ph = $loaderPlan.Phases | Where-Object { $_.Name -eq $Phase }
if (-not $ph) { Write-Host "Unknown phase '$Phase' for $Loader. Phases: $(($loaderPlan.Phases | ForEach-Object { $_.Name }) -join ', ')" -ForegroundColor Red; exit 4 }

foreach ($k in @($Set.Keys)) {
    $regexes = @($ph.Steps | ForEach-Object { $st = Get-Opt $_ 'Settings'; if ($st -and $st.ContainsKey($k)) { $st[$k] } })
    if ($regexes.Count -eq 0) { Write-Host "Setting '$k' is not used by any step of $Loader/$Phase; nothing ran." -ForegroundColor Red; exit 4 }
    if (@($regexes | Where-Object { $_ -match '\bBIT\b' }).Count -gt 0) {
        $v = $Set[$k]
        if ($v -is [bool]) { $Set[$k] = [int]$v }
        elseif ([string]$v -notin '0', '1') { Write-Host "Setting '$k' is a BIT: give 0 or 1 (got '$v'); nothing ran." -ForegroundColor Red; exit 4 }
        else { $Set[$k] = [int][string]$v }
    }
}
foreach ($k in @(Get-Opt $ph 'Require')) {
    if ($k -and -not $Set.ContainsKey($k)) { Write-Host "$Loader/$Phase needs -Set @{ $k = ... }: $($ph.When)" -ForegroundColor Red; exit 4 }
}
foreach ($id in $Rerun) {
    if (-not ($ph.Steps | Where-Object { $_.Id -eq $id })) { Write-Host "-Rerun: no step '$id' in $Loader/$Phase; nothing ran." -ForegroundColor Red; exit 4 }
}

if (-not (Test-Path -LiteralPath $LogDir)) { New-Item -ItemType Directory -Path $LogDir | Out-Null }
$script:LogPath = Join-Path $LogDir ('{0}_{1}_{2}.log' -f $Loader, $Phase, (Get-Date -Format 'yyyy_MM_dd_HH_mm_ss'))

$steps = @($ph.Steps)
if ($From) {
    $idx = -1
    for ($i = 0; $i -lt $steps.Count; $i++) { if ($steps[$i].Id -eq $From) { $idx = $i; break } }
    if ($idx -lt 0) { Write-Host "No step '$From' in $Loader/$Phase." -ForegroundColor Red; exit 4 }
    $steps = $steps[$idx..($steps.Count - 1)]
}

Write-Log "$Loader / $Phase on $Server" 'Cyan'
Write-Log "   $($ph.When)"
Write-Log "   log: $($script:LogPath)"
foreach ($s in $steps) { Write-Log ('   step {0,-17} {1}' -f $s.Id, (Get-StepLabel $s)) }
if ($Set.Count -gt 0) { Write-Log ('   settings: ' + (($Set.Keys | ForEach-Object { "$_ = $(Format-SqlValue $Set[$_])" }) -join '; ')) 'Cyan' }
if ($Rerun.Count -gt 0) { Write-Log ('   forced to run despite their markers: ' + ($Rerun -join ', ')) 'Cyan' }

if (-not $Force) {
    Write-Host ''
    Write-Host "These are PRODUCTION writes to $Server. Type the loader name ($Loader) to start:" -ForegroundColor Yellow
    if ((Read-Host) -ne $Loader) { Write-Log 'Not confirmed; nothing ran.' 'Yellow'; exit 4 }
}

# Compare a checksum taken earlier in this phase; $true when unchanged. The baseline is removed
# afterwards, so a later invocation takes a fresh one (the other module's own legacy keeps writing).
function Compare-Checksum($Step) {
    $f = Get-ChecksumFile $Step.Key
    if (-not (Test-Path -LiteralPath $f)) { Write-Log "   no saved checksum for $($Step.Key) to compare with." 'Yellow'; return $null }
    $was = (Get-Content -LiteralPath $f -Raw).Trim()
    $cur = Get-Checksum $Step.SourceIds
    Remove-Item -LiteralPath $f -Force
    if ($was -eq $cur) { Write-Log "   $($Step.Text): unchanged ($cur)." 'Green'; return $true }
    Write-Log "   CHECKSUM CHANGED: before $was, after $cur. If the other module's own legacy or merge did not run in between, its rows were touched: stop and investigate (SwitchBack is the rollback)." 'Red'
    return $false
}

foreach ($s in $steps) {
    $kind = Get-Opt $s 'Kind'
    $script:Auto = @{}
    Write-Log ''
    Write-Log ("== {0}: {1}" -f $s.Id, (Get-StepLabel $s)) 'Cyan'

    if (-not $kind) {
        if ($Rerun -contains $s.Id) { Write-Log '   -Rerun: its completion marker is ignored.' 'Cyan' }
        elseif (Get-Opt $s 'Done') {
            try { $d = Test-Done $s -Throw }
            catch {
                if (-not (Get-Opt $s 'DoneMayFail')) { Write-Log "   its completion check could not run, so the runner stops rather than guess: $($_.Exception.Message)" 'Red'; exit 1 }
                $d = $false
            }
            if ($d) { Write-Log '   already complete (marker present); skipped.' 'Green'; continue }
        }
    }

    $w = Get-Opt $s 'Window'
    if ($w -and -not $IgnoreWindow) {
        $why = Test-Window $w (Get-CentralNow)
        if ($why) { Write-Log "   outside its window ($why). Re-run the phase then; finished steps are skipped." 'Yellow'; exit 2 }
        # A long step's budget is bounded by the end of its window, unless given with -Set.
        $fit = Get-Opt $s 'FitMinutes'
        if ($fit -and -not $Set.ContainsKey($fit)) {
            $left = Get-MinutesLeft $w (Get-CentralNow)
            if ($null -ne $left) {
                $reserve = Get-Opt $s 'ReserveMinutes'; if (-not $reserve) { $reserve = 30 }
                $budget = $left - $reserve
                if ($budget -lt 10) { Write-Log "   only $left minute(s) of its window are left ($reserve reserved for its final part); re-run in the next window." 'Yellow'; exit 2 }
                $script:Auto[$fit] = $budget
                Write-Log "   @$($fit) = $($budget): the window ends in $left minute(s), $reserve reserved." 'Cyan'
            }
        }
    }

    if ($kind -eq 'ChecksumBefore') {
        $v = Get-Checksum $s.SourceIds
        Set-Content -LiteralPath (Get-ChecksumFile $s.Key) -Value $v -Encoding UTF8
        Write-Log "   $($s.Text): $v (saved)" 'Green'
        continue
    }
    if ($kind -eq 'ChecksumAfter') {
        $ok = Compare-Checksum $s
        if ($null -eq $ok) { exit 3 }
        if (-not $ok) { exit 1 }
        continue
    }

    $res = Invoke-SqlScript $s
    if ($res.Failed -or $res.TranLeft -gt 0) {
        Write-Log "   FAILED. Fix the cause, then re-run: .\scripts\Invoke-MakoSwitch.ps1 -Loader $Loader -Phase $Phase -From $($s.Id)" 'Red'
        exit 1
    }
    $reviewRx = Get-Opt $s 'Review'
    if ($reviewRx -and @($res.Messages | Where-Object { $_ -match $reviewRx }).Count -gt 0) {
        Write-Log "   REVIEW: $($s.ReviewText)" 'Yellow'
        exit 3
    }
    $againRx = Get-Opt $s 'Again'
    if ($againRx -and @($res.Messages | Where-Object { $_ -match $againRx }).Count -gt 0) {
        # Before stopping, compare any checksum this phase took, so the first catch-up is checked.
        foreach ($later in @($steps | Where-Object { (Get-Opt $_ 'Kind') -eq 'ChecksumAfter' })) {
            $ok = Compare-Checksum $later
            if ($ok -eq $false) { exit 1 }
        }
        Write-Log "   not finished yet. $(Get-Opt $s 'Retry')" 'Yellow'
        Write-Log "   Then: .\scripts\Invoke-MakoSwitch.ps1 -Loader $Loader -Phase $Phase" 'Yellow'
        exit 2
    }
    $must = Get-Opt $s 'MustSay'
    if ($must) {
        $n = @($res.Messages | Where-Object { $_ -match $must.Pattern }).Count
        if ($n -lt $must.Count) {
            Write-Log "   ran without error, but only $n of $($must.Count) parts reported '$($must.Pattern)'. $(Get-Opt $s 'Retry')" 'Yellow'
            exit 2
        }
    }
    if ((Get-Opt $s 'PostDone') -or (Get-Opt $s 'Done')) {
        $after = $null
        try { $after = Test-Done $s -Throw -Key 'PostDone' } catch { Write-Log "   its completion check could not run: $($_.Exception.Message)" 'Red'; exit 1 }
        if (-not $after) {
            Write-Log "   ran without error, but its completion marker is not there yet. $(Get-Opt $s 'Retry')" 'Yellow'
            Write-Log "   Then: .\scripts\Invoke-MakoSwitch.ps1 -Loader $Loader -Phase $Phase" 'Yellow'
            exit 2
        }
    }
    Write-Log '   ok.' 'Green'
}

Write-Log ''
Write-Log "$Loader / $Phase complete. $($ph.After)" 'Green'
exit 0
