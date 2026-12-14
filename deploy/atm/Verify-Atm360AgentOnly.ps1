#Requires -Version 5.1
<#
.SYNOPSIS
    Health check for an installed ATM360 Agent-only production ATM, in two independent levels. Read-only. Exit code 0 = level 1 passes, 1 = level 1 has a FAIL,
    2 = level 1 passes but -RequireHardware was given and level 2 is not PASS.
.DESCRIPTION
    LEVEL 1 - INSTALLATION HEALTH (is the Agent installed and running correctly?): files and package hashes, the configuration (the Agent's own validator plus the production
    policy rules), the Windows service (installed, running, LocalSystem, delayed start, recovery), a fresh heartbeat. A heartbeat proves the process is alive and nothing more.
    LEVEL 2 - HARDWARE MONITORING HEALTH (is it actually monitoring the ATM's devices?): XFS manager initialised, devices connected, status reads succeeding, event subscriptions
    registered, journal operational, the Agent's own health verdict. Read from the heartbeat's Diagnostics block. Each check is PASS, WARN, FAIL or UNKNOWN; UNKNOWN means "not proved
    yet" and is never reported as PASS. An installation can pass level 1 while level 2 is UNKNOWN or FAIL: that is a correctly installed Agent that cannot (yet) see the hardware.
    -PassThru returns the result objects (each has Level 1 or 2). Hardware tests on real vendor XFS remain separate lab evidence: a level 2 PASS here is the Agent's own claim.
#>
[CmdletBinding()]
param(
    [string]$InstallPath = "${env:ProgramFiles(x86)}\ATM360\Agent",
    [string]$DataDirectory = "$env:ProgramData\ATM360",
    [string]$ServiceName = 'ATM360Agent',
    [int]$HeartbeatMaxAgeSeconds = 120,
    [switch]$RequireHardware,
    [switch]$Quiet,
    [switch]$PassThru,
    [switch]$Json
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '_AgentOnlyCommon.ps1')
$r = New-Object System.Collections.Generic.List[object]
function Add($id, $ok, $detail, [switch]$Warn) { $r.Add([pscustomobject]@{ Id = $id; Status = $(if ($ok) { 'PASS' } elseif ($Warn) { 'WARN' } else { 'FAIL' }); Detail = $detail; Level = 1 }) }
function AddAll($items, [int]$level) { foreach ($x in $items) { $r.Add([pscustomobject]@{ Id = $x.Id; Status = $x.Status; Detail = $x.Detail; Level = $level }) } }

# ---- level 1 ----
AddAll (Test-AgentOnlyLayout -InstallPath $InstallPath) 1
$sums = Join-Path $InstallPath 'SHA256SUMS.txt'
if (Test-Path -LiteralPath $sums) { AddAll @(Test-PackageIntegrity -Root $InstallPath -SumsFile $sums) 1 }
else { Add 'INT-001' $false 'No SHA256SUMS.txt beside the installed files: integrity was not checked.' -Warn }

$local = Join-Path $DataDirectory 'appsettings.Local.json'
$exe = Join-Path $InstallPath 'ATM360.Agent.exe'
if (Test-Path -LiteralPath $local) {
    # the Agent's own validator (exit 78 = rejected) plus the production policy rules; the PowerShell schema mirror is used only if the Agent cannot be run
    $scratch = Join-Path ([IO.Path]::GetTempPath()) ('atm360-verify-' + [guid]::NewGuid().ToString('N'))
    AddAll (Test-AgentOnlyPreflight -ConfigPath $local -AgentExe $(if (Test-Path -LiteralPath $exe) { $exe } else { $null }) -ScratchRoot $scratch) 1
} else { Add 'CFG-000' $false "No site configuration at $local." }

$svc = if (Get-Command Get-Service -ErrorAction SilentlyContinue) { Get-Service -Name $ServiceName -ErrorAction SilentlyContinue } else { $null }
if ($svc) {
    Add 'SVC-001' ($svc.Status -eq 'Running') "Service $ServiceName is $($svc.Status)."
    $cim = Get-CimInstance Win32_Service -Filter "Name='$ServiceName'" -ErrorAction SilentlyContinue
    if ($cim) { Add 'SVC-004' ($cim.StartName -eq 'LocalSystem') "Service account is $($cim.StartName) (expected LocalSystem)." }
    $q = (& sc.exe qc $ServiceName) -join "`n"
    Add 'SVC-002' ($q -match 'DELAYED') 'Start type is automatic (delayed), so the agent does not race the XFS manager.'
    $f = (& sc.exe qfailure $ServiceName) -join "`n"
    Add 'SVC-003' ($f -match 'RESTART') 'Failure recovery restarts the service with growing delays.'
} else { Add 'SVC-001' $false "Service $ServiceName is not installed (or this is not Windows)." }
$hb = Test-Heartbeat -Path (Join-Path $DataDirectory 'heartbeat.json') -MaxAgeSeconds $HeartbeatMaxAgeSeconds
$r.Add([pscustomobject]@{ Id = $hb.Id; Status = $hb.Status; Detail = $hb.Detail; Level = 1 })

# ---- level 2 ----
AddAll (Test-AgentHardwareHealth -HeartbeatPath (Join-Path $DataDirectory 'heartbeat.json') -MaxAgeSeconds $HeartbeatMaxAgeSeconds) 2

$l1 = @($r | Where-Object Level -eq 1); $l2 = @($r | Where-Object Level -eq 2)
$l1State = if (@($l1 | Where-Object Status -eq 'FAIL').Count) { 'FAIL' } else { 'PASS' }
$l2State = if (@($l2 | Where-Object Status -eq 'FAIL').Count) { 'FAIL' } elseif (@($l2 | Where-Object Status -eq 'UNKNOWN').Count) { 'UNKNOWN' } elseif (@($l2 | Where-Object Status -eq 'WARN').Count) { 'WARN' } else { 'PASS' }
if ($Json) { [pscustomobject]@{ Level1 = $l1State; Level2 = $l2State; Checks = $r } | ConvertTo-Json -Depth 5 }
elseif (-not $Quiet) {
    Write-Host '--- LEVEL 1: INSTALLATION HEALTH ---'; $null = Write-Results $l1
    Write-Host '--- LEVEL 2: HARDWARE MONITORING HEALTH ---'; $null = Write-Results $l2
    Write-Host ("LEVEL 1 INSTALLATION HEALTH: {0}    LEVEL 2 HARDWARE MONITORING HEALTH: {1}" -f $l1State, $l2State)
    if ($l1State -eq 'PASS' -and $l2State -ne 'PASS') { Write-Host 'The Agent is installed correctly. Hardware monitoring is not proved: do not report this ATM as monitored until level 2 passes against the real devices.' -ForegroundColor Yellow }
}
if ($PassThru) { return $r }
if ($l1State -eq 'FAIL') { exit 1 }
if ($RequireHardware -and $l2State -ne 'PASS') { exit 2 }
