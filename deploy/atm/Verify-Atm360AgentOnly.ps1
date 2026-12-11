#Requires -Version 5.1
<#
.SYNOPSIS
    Health check for an installed ATM360 Agent-only production ATM. Read-only: files, service state, configuration, heartbeat. Exit code 0 = no FAIL, 1 = at least one.
.DESCRIPTION
    Checks: the install folder holds the Agent and nothing from the lab package; package hashes (when SHA256SUMS.txt is present); the effective configuration;
    the service (installed, running, delayed start, recovery); a fresh heartbeat in state Running. -PassThru returns the result objects.
#>
[CmdletBinding()]
param(
    [string]$InstallPath = "${env:ProgramFiles(x86)}\ATM360\Agent",
    [string]$DataDirectory = "$env:ProgramData\ATM360",
    [string]$ServiceName = 'ATM360Agent',
    [int]$HeartbeatMaxAgeSeconds = 120,
    [switch]$Quiet,
    [switch]$PassThru,
    [switch]$Json
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '_AgentOnlyCommon.ps1')
$r = New-Object System.Collections.Generic.List[object]
function Add($id, $ok, $detail, [switch]$Warn) { $r.Add([pscustomobject]@{ Id = $id; Status = $(if ($ok) { 'PASS' } elseif ($Warn) { 'WARN' } else { 'FAIL' }); Detail = $detail }) }

foreach ($x in Test-AgentOnlyLayout -InstallPath $InstallPath) { $r.Add($x) }
$sums = Join-Path $InstallPath 'SHA256SUMS.txt'
if (Test-Path -LiteralPath $sums) { $r.Add((Test-PackageIntegrity -Root $InstallPath -SumsFile $sums)) }
else { Add 'INT-001' $false 'No SHA256SUMS.txt beside the installed files: integrity was not checked.' -Warn }

$local = Join-Path $DataDirectory 'appsettings.Local.json'
$defaults = Join-Path $InstallPath 'appsettings.json'
if (Test-Path -LiteralPath $local) {
    $defJson = if (Test-Path -LiteralPath $defaults) { Get-Content -LiteralPath $defaults -Raw } else { '{}' }
    foreach ($x in Test-AgentOnlyConfiguration -Json (Get-Content -LiteralPath $local -Raw) -DefaultsJson $defJson) { $r.Add($x) }
} else { Add 'CFG-000' $false "No site configuration at $local." }

$svc = if (Get-Command Get-Service -ErrorAction SilentlyContinue) { Get-Service -Name $ServiceName -ErrorAction SilentlyContinue } else { $null }
if ($svc) {
    Add 'SVC-001' ($svc.Status -eq 'Running') "Service $ServiceName is $($svc.Status)."
    $q = (& sc.exe qc $ServiceName) -join "`n"
    Add 'SVC-002' ($q -match 'DELAYED') 'Start type is automatic (delayed), so the agent does not race the XFS manager.'
    $f = (& sc.exe qfailure $ServiceName) -join "`n"
    Add 'SVC-003' ($f -match 'RESTART') 'Failure recovery restarts the service with growing delays.'
} else { Add 'SVC-001' $false "Service $ServiceName is not installed (or this is not Windows)." }
$r.Add((Test-Heartbeat -Path (Join-Path $DataDirectory 'heartbeat.json') -MaxAgeSeconds $HeartbeatMaxAgeSeconds))

if ($Json) { $r | ConvertTo-Json }
elseif (-not $Quiet) { $fails = Write-Results $r; Write-Host $(if ($fails) { "$fails check(s) FAILED: this ATM is not ready." } else { 'All checks passed.' }) }
if ($PassThru) { return $r }
if (@($r | Where-Object Status -eq 'FAIL').Count -gt 0) { exit 1 }
