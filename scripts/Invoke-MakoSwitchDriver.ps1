<#
.SYNOPSIS
    Runs the remaining API_Loader conversions (TCEnergy, PGE, SoCalGas, ERCOT) unattended, phase by
    phase, through Invoke-MakoSwitch.ps1, waiting for each step's time window.

.DESCRIPTION
    🔒 PRODUCTION WRITES to ARMH-OPSDB01 (owner only), except -DryRun and -SelfTest.

    At the start it turns on the named loaders' dispatcher schedules (core.LoaderSchedule.IsEnabled = 1)
    so they begin filling their own databases. Then, every -TickMinutes, it runs each loader's current
    phase with Invoke-MakoSwitch.ps1 -Force and acts on the exit code:
        0        the phase is complete: go straight on to the next phase;
        2        outside a window, or not finished: try again next tick;
        1, 3, 4  the loader STOPS here (failed, review needed, refused). The other loaders carry on.
    A runner exception (network, server restart) is retried next tick, three times in a row at most.
    The drops (Later / Later2) are never run.

        TCEnergy  Prepare, Switch (-IncludeGpMmcf, default 0: GP MMCF stays on the legacy)
        PGE       Shared, Prepare, Switch
        SoCalGas  Shared, Prepare, Switch     (Shared runs once, for whichever comes first)
        ERCOT     Prepare, Build (nightly until both builds are ready), Switch (started 18:07-21:00 CT only)

    Run ERCOT in its own window. Its Build and its catch-up hold the driver for 12-17 hours, and the
    others would miss their windows:
        .\scripts\Invoke-MakoSwitchDriver.ps1 -Loaders TCEnergy, PGE, SoCalGas
        .\scripts\Invoke-MakoSwitchDriver.ps1 -Loaders ERCOT

    Finished phases are recorded in <LogDir>\state\driver-<Loader>.json, so a restarted driver skips
    them. Every runner log is kept, except a run that only found its window closed.
    Keep the PC awake and on the network. Closing the window stops the driver; a running script rolls
    back its open transaction and resumes when the phase runs again. Do not run Invoke-MakoSwitch.ps1
    by hand for a loader while its driver is running.

.PARAMETER Loaders
    TCEnergy, PGE, SoCalGas (together), or ERCOT (alone).

.PARAMETER IncludeGpMmcf
    TCEnergy's Switch setting. 0 (default) keeps GP MMCF (API_Info 23) on the legacy; 1 switches it too,
    only if gate G-T1 passed. Later: .\scripts\Invoke-MakoSwitch.ps1 -Loader TCEnergy -Phase Switch -Set @{ IncludeGpMmcf = 1 }

.PARAMETER DryRun
    Read-only: shows the schedules, each loader's recorded progress and the runner's -Plan.

.PARAMETER SelfTest
    Tests the driver's own logic with a fake runner and clock. Touches no database.

.EXAMPLE
    .\scripts\Invoke-MakoSwitchDriver.ps1 -Loaders TCEnergy, PGE, SoCalGas -DryRun
    .\scripts\Invoke-MakoSwitchDriver.ps1 -Loaders TCEnergy, PGE, SoCalGas
    .\scripts\Invoke-MakoSwitchDriver.ps1 -Loaders ERCOT
#>
[CmdletBinding()]
param(
    [ValidateSet('TCEnergy', 'PGE', 'SoCalGas', 'ERCOT')]
    [string[]] $Loaders,
    [ValidateSet(0, 1)] [int] $IncludeGpMmcf = 0,
    [ValidateRange(1, 60)] [int] $TickMinutes = 10,
    [switch] $DryRun,
    [switch] $SelfTest,
    [switch] $Force,
    [string] $Server = 'ARMH-OPSDB01',
    [string] $LogDir = (Join-Path $PSScriptRoot '..\scratchpad\mako-switch-logs')
)

Set-StrictMode -Version 2.0
$ErrorActionPreference = 'Stop'
$RunnerPath = Join-Path $PSScriptRoot 'Invoke-MakoSwitch.ps1'
$Priority = 'TCEnergy', 'PGE', 'SoCalGas', 'ERCOT'

$script:State = [ordered]@{}
$script:StateDir = Join-Path $LogDir 'state'
$script:DriverLog = $null
$script:Mutexes = @()
$script:Quiet = $false

# =====================================================================================
# Helpers
# =====================================================================================
function Write-DriverLog([string] $Text, [string] $Color = '') {
    $line = '{0}  [driver] {1}' -f (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'), $Text
    if (-not $script:Quiet) { if ($Color) { Write-Host $line -ForegroundColor $Color } else { Write-Host $line } }
    if ($script:DriverLog) { Add-Content -LiteralPath $script:DriverLog -Value $line -Encoding UTF8 }
}

function Get-CentralNow {
    $tz = [TimeZoneInfo]::FindSystemTimeZoneById('Central Standard Time')
    return [TimeZoneInfo]::ConvertTimeFromUtc([DateTime]::UtcNow, $tz)
}

# 'HH:mm-HH:mm', inclusive, not across midnight.
function Test-InWindow([string] $Spec, [DateTime] $Now) {
    $a, $b = $Spec -split '-'
    $t = $Now.TimeOfDay
    return ($t -ge [TimeSpan]::Parse($a) -and $t -le [TimeSpan]::Parse($b))
}

function Get-ExitText([int] $Code) {
    switch ($Code) { 1 { 'a step failed' } 3 { 'review needed' } 4 { 'refused before anything ran' } default { 'unexpected exit code' } }
}

# $null when the set of loaders is allowed, else why not.
function Test-LoaderMix([string[]] $Names) {
    if (-not $Names -or $Names.Count -eq 0) { return 'Name the loaders: -Loaders TCEnergy, PGE, SoCalGas   or   -Loaders ERCOT' }
    if ($Names -contains 'ERCOT' -and $Names.Count -gt 1) {
        return 'Run ERCOT in its own driver window: its Build and catch-up hold the driver for 12-17 hours, and the other loaders would miss their windows.'
    }
    return $null
}

function New-PhaseList([string] $Loader, [int] $Gp) {
    switch ($Loader) {
        'TCEnergy' { return @(@{ Name = 'Prepare' }, @{ Name = 'Switch'; Set = @{ IncludeGpMmcf = $Gp } }) }
        'PGE'      { return @(@{ Name = 'Shared' }, @{ Name = 'Prepare' }, @{ Name = 'Switch' }) }
        'SoCalGas' { return @(@{ Name = 'Shared' }, @{ Name = 'Prepare' }, @{ Name = 'Switch' }) }
        'ERCOT'    { return @(@{ Name = 'Prepare' }, @{ Name = 'Build' }, @{ Name = 'Switch'; StartWindow = '18:07-21:00' }) }
    }
    throw "No phases for $Loader."
}

function Get-StatePath([string] $Loader) { return (Join-Path $script:StateDir "driver-$Loader.json") }

function Save-LoaderState([string] $Loader) {
    if (-not (Test-Path -LiteralPath $script:StateDir)) { New-Item -ItemType Directory -Path $script:StateDir | Out-Null }
    $st = $script:State[$Loader]
    $json = '{{"Completed":[{0}],"Started":[{1}]}}' -f ((@($st.Completed) | ForEach-Object { '"' + $_ + '"' }) -join ','), ((@($st.Started) | ForEach-Object { '"' + $_ + '"' }) -join ',')
    Set-Content -LiteralPath (Get-StatePath $Loader) -Value $json -Encoding UTF8
}

function Initialize-State([string[]] $Names, [int] $Gp) {
    $script:State = [ordered]@{}
    foreach ($l in @($Priority | Where-Object { $Names -contains $_ })) {
        $phases = @(New-PhaseList $l $Gp)
        $completed = New-Object System.Collections.ArrayList
        $started = New-Object System.Collections.ArrayList
        $p = Get-StatePath $l
        if (Test-Path -LiteralPath $p) {
            $saved = Get-Content -LiteralPath $p -Raw | ConvertFrom-Json
            foreach ($n in @($saved.Completed)) { if ($n) { [void]$completed.Add([string]$n) } }
            foreach ($n in @($saved.Started)) { if ($n) { [void]$started.Add([string]$n) } }
        }
        $idx = 0
        while ($idx -lt $phases.Count -and $completed -contains $phases[$idx].Name) { $idx++ }
        $script:State[$l] = @{
            Phases = $phases; Index = $idx; Errors = 0; Completed = $completed; Started = $started
            Status = $(if ($idx -ge $phases.Count) { 'Done' } else { 'Running' })
            Note   = $(if ($idx -ge $phases.Count) { 'all phases complete' } elseif ($idx -gt 0) { "resuming at $($phases[$idx].Name)" } else { 'not started' })
        }
    }
}

function Stop-Loader([string] $Loader, [string] $Why) {
    $st = $script:State[$Loader]
    $st.Status = 'Stopped'
    $st.Note = "STOPPED at $($st.Phases[$st.Index].Name): $Why"
    Write-DriverLog "$Loader $($st.Note). Read its runner log, fix the cause, then start the driver again (it resumes)." 'Red'
    if (-not $script:Quiet) { try { 1..3 | ForEach-Object { [console]::Beep(880, 400) } } catch { } }
}

function Update-Title {
    if ($script:Quiet) { return }
    $parts = foreach ($l in $script:State.Keys) {
        $st = $script:State[$l]
        $where = if ($st.Status -eq 'Running') { $st.Phases[$st.Index].Name } else { $st.Status }
        "{0}: {1}" -f $l, $where
    }
    try { $Host.UI.RawUI.WindowTitle = 'MakoSwitch driver | ' + ($parts -join ' | ') } catch { }
}

# One pass over the loaders. $RunPhase: { param($Loader, $Phase, $Set) -> exit code }; $Now: { -> Central DateTime }.
function Invoke-DriverPass([scriptblock] $RunPhase, [scriptblock] $Now) {
    foreach ($l in @($script:State.Keys)) {
        $st = $script:State[$l]
        while ($st.Status -eq 'Running') {
            $ph = $st.Phases[$st.Index]
            if ($ph.ContainsKey('StartWindow') -and -not ($st.Started -contains $ph.Name)) {
                if (-not (Test-InWindow $ph.StartWindow (& $Now))) {
                    $st.Note = "waiting for $($ph.StartWindow) Central to start $($ph.Name)"
                    break
                }
                [void]$st.Started.Add($ph.Name)
                Save-LoaderState $l
            }
            Update-Title
            Write-DriverLog "$l / $($ph.Name): running the phase."
            $set = if ($ph.ContainsKey('Set')) { $ph.Set.Clone() } else { @{} }
            try { $code = [int](& $RunPhase $l $ph.Name $set) }
            catch {
                $st.Errors++
                Write-DriverLog "$l / $($ph.Name): the runner threw ($($st.Errors) in a row): $($_.Exception.Message)" 'Yellow'
                if ($st.Errors -ge 3) { Stop-Loader $l "three runner errors in a row; the last: $($_.Exception.Message)" }
                else { $st.Note = "$($ph.Name): retrying after a runner error" }
                break
            }
            $st.Errors = 0
            if ($code -eq 0) {
                [void]$st.Completed.Add($ph.Name)
                Save-LoaderState $l
                Write-DriverLog "$l / $($ph.Name): complete." 'Green'
                $st.Index++
                if ($st.Index -ge $st.Phases.Count) {
                    $st.Status = 'Done'; $st.Note = 'all phases complete'
                    Write-DriverLog "$l : SWITCHED. Every phase is complete." 'Green'
                }
                continue
            }
            if ($code -eq 2) { $st.Note = "$($ph.Name): waiting, re-run next tick"; break }
            Stop-Loader $l ('{0} exited {1}, {2}' -f $ph.Name, $code, (Get-ExitText $code))
            break
        }
    }
    Update-Title
}

# A runner log that only says its window is closed is noise (one every tick); delete it.
function Remove-WindowOnlyLog([string] $Dir, [string] $Loader, [string] $Phase, [DateTime] $Since, [int] $Code) {
    if ($Code -ne 2) { return }
    foreach ($f in @(Get-ChildItem -LiteralPath $Dir -Filter ('{0}_{1}_*.log' -f $Loader, $Phase) -File -ErrorAction SilentlyContinue | Where-Object { $_.LastWriteTime -ge $Since.AddSeconds(-2) })) {
        $text = [IO.File]::ReadAllText($f.FullName)
        if ($text -match 'outside its window|of its window are left' -and $text -notmatch '(?m)^\d{2}:\d{2}:\d{2}\s+ok\.\s*$') {
            Remove-Item -LiteralPath $f.FullName -Force
        }
    }
}

function New-Connection([string] $Database) {
    $cn = New-Object System.Data.SqlClient.SqlConnection "Server=$Server;Database=$Database;Integrated Security=SSPI;Application Name=Invoke-MakoSwitchDriver;Pooling=false"
    $cn.Open()
    return $cn
}

function Get-NameList([string[]] $Names) { return (($Names | ForEach-Object { "N'$_'" }) -join ', ') }

function Show-Schedules([string[]] $Names) {
    $cn = New-Connection 'DataLoaderPlatform'
    try {
        $c = $cn.CreateCommand()
        $c.CommandText = @"
SELECT li.Name, s.IsEnabled, s.ModifiedAt, c.CronExpression
    FROM core.LoaderSchedule AS s
        INNER JOIN core.LoaderInfo AS li
            ON li.Id = s.LoaderId
        LEFT OUTER JOIN core.LoaderScheduleCron AS c
            ON c.LoaderId = s.LoaderId
    WHERE li.Name IN ($(Get-NameList $Names))
    ORDER BY li.Name;
"@
        $r = $c.ExecuteReader()
        while ($r.Read()) { Write-DriverLog ('   schedule {0,-9} IsEnabled = {1}  cron {2}' -f $r['Name'], $r['IsEnabled'], $r['CronExpression']) }
        $r.Close()
    }
    finally { $cn.Close() }
}

function Enable-Schedules([string[]] $Names) {
    $cn = New-Connection 'DataLoaderPlatform'
    try {
        $c = $cn.CreateCommand()
        $c.CommandText = @"
UPDATE s
    SET IsEnabled = 1
    FROM core.LoaderSchedule AS s
        INNER JOIN core.LoaderInfo AS li
            ON li.Id = s.LoaderId
    WHERE li.Name IN ($(Get-NameList $Names))
      AND s.IsEnabled = 0;
"@
        $n = $c.ExecuteNonQuery()
        Write-DriverLog "dispatcher schedules turned on: $n (already on: $($Names.Count - $n))." 'Green'
    }
    finally { $cn.Close() }
    Show-Schedules $Names
}

function Lock-Loaders([string[]] $Names) {
    $keys = @($Names)
    if ($Names -contains 'PGE' -or $Names -contains 'SoCalGas') { $keys += 'Shared' }
    foreach ($k in $keys) {
        $m = [System.Threading.Mutex]::new($false, "Local\MakoSwitchDriver_$k")
        $got = $false
        try { $got = $m.WaitOne(0) } catch [System.Threading.AbandonedMutexException] { $got = $true }
        if (-not $got) { return $k }
        $script:Mutexes += $m
    }
    return $null
}

# =====================================================================================
# Self-test (fake runner and clock; no database)
# =====================================================================================
if ($SelfTest) {
    $tmp = Join-Path ([IO.Path]::GetTempPath()) ('mako-driver-selftest-' + [guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $tmp | Out-Null
    $script:StateDir = Join-Path $tmp 'state'
    $script:Quiet = $true
    $pass = 0; $fail = 0
    function Assert([bool] $Ok, [string] $What) {
        if ($Ok) { $script:pass++; Write-Host "  PASS  $What" -ForegroundColor Green }
        else { $script:fail++; Write-Host "  FAIL  $What" -ForegroundColor Red }
    }
    # Scripted answers: key 'Loader/Phase' -> queue of codes (or 'throw').
    $script:Script = @{}
    $script:Calls = New-Object System.Collections.Generic.List[string]
    $script:LastSet = @{}
    $fake = {
        param($L, $P, $S)
        $k = "$L/$P"
        $script:Calls.Add($k)
        $script:LastSet[$k] = $S
        $q = $script:Script[$k]
        if ($null -eq $q -or @($q).Count -eq 0) { throw "no scripted answer for $k" }
        $a = $q[0]; $script:Script[$k] = @($q | Select-Object -Skip 1)
        if ($a -eq 'throw') { throw "simulated network error" }
        return [int]$a
    }
    $script:Clock = [DateTime]'2026-12-23 00:20'
    $now = { $script:Clock }
    try {
        # 1. TCEnergy: exit 2 waits, exit 0 goes straight on; Switch gets IncludeGpMmcf; progress persisted.
        Initialize-State @('TCEnergy') 0
        $script:Script = @{ 'TCEnergy/Prepare' = @(2, 0); 'TCEnergy/Switch' = @(0) }
        Invoke-DriverPass $fake $now
        Assert ($script:State['TCEnergy'].Status -eq 'Running' -and $script:State['TCEnergy'].Index -eq 0) 'exit 2 leaves the loader on the same phase'
        Invoke-DriverPass $fake $now
        Assert ($script:State['TCEnergy'].Status -eq 'Done') 'exit 0 goes straight on to the next phase in the same pass'
        Assert ($script:LastSet['TCEnergy/Switch'].ContainsKey('IncludeGpMmcf') -and $script:LastSet['TCEnergy/Switch'].IncludeGpMmcf -eq 0) 'TCEnergy Switch gets -Set IncludeGpMmcf'
        Assert (-not $script:LastSet['TCEnergy/Prepare'].ContainsKey('IncludeGpMmcf')) 'Prepare gets no IncludeGpMmcf (the runner would refuse it)'
        Initialize-State @('TCEnergy') 0
        $script:Calls.Clear()
        Invoke-DriverPass $fake $now
        Assert ($script:State['TCEnergy'].Status -eq 'Done' -and $script:Calls.Count -eq 0) 'a restarted driver skips recorded phases'

        # 2. A failure stops that loader only; order is TCEnergy, PGE, SoCalGas whatever the order given.
        Initialize-State @('SoCalGas', 'PGE') 0
        Assert ((@($script:State.Keys) -join ',') -eq 'PGE,SoCalGas') 'loaders run in priority order'
        $script:Script = @{ 'PGE/Shared' = @(0); 'PGE/Prepare' = @(1); 'SoCalGas/Shared' = @(0); 'SoCalGas/Prepare' = @(0); 'SoCalGas/Switch' = @(2) }
        $script:Calls.Clear()
        Invoke-DriverPass $fake $now
        Assert ($script:State['PGE'].Status -eq 'Stopped') 'exit 1 stops the loader'
        Assert ($script:State['SoCalGas'].Status -eq 'Running' -and $script:State['SoCalGas'].Phases[$script:State['SoCalGas'].Index].Name -eq 'Switch') 'the other loader carries on'
        Invoke-DriverPass $fake $now
        Assert (-not ($script:Calls | Where-Object { $_ -like 'PGE/*' } | Select-Object -Skip 2)) 'a stopped loader is not run again'
        foreach ($c in 3, 4) {
            Initialize-State @('PGE') 0
            $script:State['PGE'].Index = 1
            $script:Script = @{ 'PGE/Prepare' = @($c) }
            Invoke-DriverPass $fake $now
            Assert ($script:State['PGE'].Status -eq 'Stopped') "exit $c stops the loader"
        }

        # 3. Runner exceptions: retried, three in a row stop the loader, a success resets the count.
        Remove-Item -LiteralPath $script:StateDir -Recurse -Force
        Initialize-State @('SoCalGas') 0
        $script:Script = @{ 'SoCalGas/Shared' = @('throw', 'throw', 0); 'SoCalGas/Prepare' = @('throw', 'throw', 2, 'throw', 'throw', 'throw') }
        1..2 | ForEach-Object { Invoke-DriverPass $fake $now }
        Assert ($script:State['SoCalGas'].Status -eq 'Running' -and $script:State['SoCalGas'].Errors -eq 2) 'two exceptions are retried'
        Invoke-DriverPass $fake $now
        Assert ($script:State['SoCalGas'].Index -eq 1 -and $script:State['SoCalGas'].Errors -eq 1) 'a success resets the count (the next phase has thrown once since)'
        Invoke-DriverPass $fake $now
        Invoke-DriverPass $fake $now
        Assert ($script:State['SoCalGas'].Status -eq 'Running' -and $script:State['SoCalGas'].Errors -eq 0) 'exit 2 also resets the count'
        1..3 | ForEach-Object { Invoke-DriverPass $fake $now }
        Assert ($script:State['SoCalGas'].Status -eq 'Stopped') 'three exceptions in a row stop the loader'

        # 4. ERCOT: Switch starts only 18:07-21:00, then continues at any hour.
        Initialize-State @('ERCOT') 0
        $script:Script = @{ 'ERCOT/Prepare' = @(0); 'ERCOT/Build' = @(2, 0); 'ERCOT/Switch' = @(2, 2, 0) }
        $script:Calls.Clear()
        $script:Clock = [DateTime]'2026-12-23 04:20'; Invoke-DriverPass $fake $now
        $script:Clock = [DateTime]'2026-12-24 05:10'; Invoke-DriverPass $fake $now
        Assert ($script:State['ERCOT'].Phases[$script:State['ERCOT'].Index].Name -eq 'Switch' -and -not ($script:Calls -contains 'ERCOT/Switch')) 'Build complete at 05:10: the Switch waits for the evening'
        $script:Clock = [DateTime]'2026-12-24 18:00'; Invoke-DriverPass $fake $now
        Assert (-not ($script:Calls -contains 'ERCOT/Switch')) 'not at 18:00'
        $script:Clock = [DateTime]'2026-12-24 18:10'; Invoke-DriverPass $fake $now
        Assert (@($script:Calls | Where-Object { $_ -eq 'ERCOT/Switch' }).Count -eq 1) 'started at 18:10'
        Initialize-State @('ERCOT') 0
        Assert ($script:State['ERCOT'].Started -contains 'Switch' -and $script:State['ERCOT'].Index -eq 2) 'the start is recorded (a restart keeps going)'
        $script:Clock = [DateTime]'2026-12-24 22:30'; Invoke-DriverPass $fake $now
        $script:Clock = [DateTime]'2026-12-25 03:00'; Invoke-DriverPass $fake $now
        Assert ($script:State['ERCOT'].Status -eq 'Done' -and @($script:Calls | Where-Object { $_ -eq 'ERCOT/Switch' }).Count -eq 3) 'once started it carries on after 21:00'

        # 5. Loader mixes, windows, log clean-up.
        Assert ($null -ne (Test-LoaderMix @('ERCOT', 'PGE'))) 'ERCOT with another loader is refused'
        Assert ($null -eq (Test-LoaderMix @('ERCOT')) -and $null -eq (Test-LoaderMix @('TCEnergy', 'PGE', 'SoCalGas'))) 'the two intended drivers are allowed'
        Assert ((Test-InWindow '18:07-21:00' ([DateTime]'2026-12-24 21:00')) -and -not (Test-InWindow '18:07-21:00' ([DateTime]'2026-12-24 18:06'))) 'start window edges'
        $since = Get-Date
        $w1 = Join-Path $tmp 'PGE_Switch_2026_12_23_00_20_00.log'
        $w2 = Join-Path $tmp 'PGE_Prepare_2026_12_23_00_20_01.log'
        $w3 = Join-Path $tmp 'PGE_Switch_2026_12_23_00_20_02.log'
        [IO.File]::WriteAllText($w1, "00:20:00  == LegacyOff: x`r`n00:20:00     outside its window (weekdays only). Re-run the phase then`r`n")
        [IO.File]::WriteAllText($w2, "00:20:01  == PG-H1: x`r`n00:20:05     ok.`r`n00:20:05  == PG-H2: x`r`n00:20:05     outside its window (x).`r`n")
        [IO.File]::WriteAllText($w3, "00:20:02  == DlpOn: x`r`n00:20:09     not finished yet.`r`n")
        Remove-WindowOnlyLog $tmp 'PGE' 'Switch' $since 2
        Remove-WindowOnlyLog $tmp 'PGE' 'Prepare' $since 2
        Assert (-not (Test-Path $w1)) 'a window-only log is deleted'
        Assert ((Test-Path $w2) -and (Test-Path $w3)) 'a log where a step ran, or work is left, is kept'
    }
    finally { Remove-Item -LiteralPath $tmp -Recurse -Force -ErrorAction SilentlyContinue }
    Write-Host ("{0} passed, {1} failed." -f $pass, $fail) -ForegroundColor $(if ($fail) { 'Red' } else { 'Green' })
    exit $(if ($fail) { 1 } else { 0 })
}

# =====================================================================================
# Main
# =====================================================================================
$why = Test-LoaderMix $Loaders
if ($why) { Write-Host $why -ForegroundColor Red; exit 4 }
if (-not (Test-Path -LiteralPath $RunnerPath)) { Write-Host "Runner not found: $RunnerPath" -ForegroundColor Red; exit 4 }
if (-not (Test-Path -LiteralPath $LogDir)) { New-Item -ItemType Directory -Path $LogDir | Out-Null }
$LogDir = (Resolve-Path -LiteralPath $LogDir).Path
$script:StateDir = Join-Path $LogDir 'state'

Initialize-State $Loaders $IncludeGpMmcf

if ($DryRun) {
    Write-DriverLog "DRY RUN (read-only) for $($script:State.Keys -join ', ') on $Server; Central now $((Get-CentralNow).ToString('yyyy-MM-dd HH:mm ddd'))."
    Show-Schedules @($script:State.Keys)
    foreach ($l in $script:State.Keys) {
        $st = $script:State[$l]
        Write-DriverLog ('   {0,-9} {1}; phases {2}; completed: {3}' -f $l, $st.Note, (($st.Phases | ForEach-Object { $_.Name }) -join ' > '), $(if ($st.Completed.Count) { $st.Completed -join ', ' } else { 'none' }))
    }
    foreach ($l in $script:State.Keys) {
        Write-Host ''
        & $RunnerPath -Loader $l -Plan -Server $Server -LogDir $LogDir | Out-Host
    }
    exit 0
}

$held = Lock-Loaders @($script:State.Keys)
if ($held) { Write-Host "Another driver in this session already runs '$held'. Close it first." -ForegroundColor Red; exit 4 }

$script:DriverLog = Join-Path $LogDir ('driver_{0}_{1}.log' -f ($script:State.Keys -join '-'), (Get-Date -Format 'yyyy_MM_dd_HH_mm_ss'))

Write-Host ''
Write-Host "PRODUCTION WRITES to $Server, unattended:" -ForegroundColor Yellow
Write-Host "  * turns on the dispatcher schedules of $($script:State.Keys -join ', ');" -ForegroundColor Yellow
Write-Host '  * runs their phases up to and including Switch: the legacy feeds are turned off and the merges turned on.' -ForegroundColor Yellow
if ($script:State.Contains('TCEnergy')) { Write-Host "  * TCEnergy with IncludeGpMmcf = $IncludeGpMmcf$(if ($IncludeGpMmcf -eq 0) { ' (GP MMCF stays on the legacy)' })." -ForegroundColor Yellow }
foreach ($l in $script:State.Keys) { Write-Host ('  {0,-9} {1}' -f $l, $script:State[$l].Note) }
if (-not $Force) {
    Write-Host 'Type GO to start:' -ForegroundColor Yellow
    if ((Read-Host) -ne 'GO') { Write-Host 'Not confirmed; nothing ran.' -ForegroundColor Yellow; exit 4 }
}

Write-DriverLog "started for $($script:State.Keys -join ', ') on $Server; tick $TickMinutes min; log $($script:DriverLog)" 'Cyan'
Enable-Schedules @($script:State.Keys)

$realRun = {
    param([string] $L, [string] $P, [hashtable] $S)
    $splat = @{ Loader = $L; Phase = $P; Force = $true; Server = $Server; LogDir = $LogDir }
    if ($S.Count -gt 0) { $splat.Set = $S }
    $since = Get-Date
    $global:LASTEXITCODE = 0
    & $RunnerPath @splat | Out-Host
    $code = $LASTEXITCODE
    Remove-WindowOnlyLog $LogDir $L $P $since $code
    return $code
}

while ($true) {
    Invoke-DriverPass $realRun { Get-CentralNow }
    $running = @($script:State.Keys | Where-Object { $script:State[$_].Status -eq 'Running' })
    foreach ($l in $script:State.Keys) { Write-DriverLog ('   {0,-9} {1,-8} {2}' -f $l, $script:State[$l].Status, $script:State[$l].Note) }
    if ($running.Count -eq 0) { break }
    Write-DriverLog "next pass at $((Get-Date).AddMinutes($TickMinutes).ToString('HH:mm')) (local)." 'DarkGray'
    Start-Sleep -Seconds ($TickMinutes * 60)
}

Write-DriverLog 'finished.' 'Cyan'
foreach ($l in $script:State.Keys) { Write-DriverLog ('   {0,-9} {1,-8} {2}' -f $l, $script:State[$l].Status, $script:State[$l].Note) $(if ($script:State[$l].Status -eq 'Done') { 'Green' } else { 'Red' }) }
if ($script:State.Contains('TCEnergy') -and $script:State['TCEnergy'].Status -eq 'Done' -and $IncludeGpMmcf -eq 0) {
    Write-DriverLog 'TCEnergy: GP MMCF (API_Info 23) is still on the legacy. Once gate G-T1 passes: .\scripts\Invoke-MakoSwitch.ps1 -Loader TCEnergy -Phase Switch -Set @{ IncludeGpMmcf = 1 }' 'Yellow'
}
Write-DriverLog 'Next: each design''s step 9 checks. The drops (-Phase Later) no sooner than 30 days after each switch.' 'Cyan'
exit $(if (@($script:State.Keys | Where-Object { $script:State[$_].Status -ne 'Done' }).Count) { 1 } else { 0 })
