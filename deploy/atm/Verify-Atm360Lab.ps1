#Requires -Version 5.1
<#
.SYNOPSIS
    Health and lab-restriction check for an installed ATM360 lab machine. Read-only: it reads files, the service state, the heartbeat and the certificate store.
    Exit code 0 = no FAIL, 1 = at least one FAIL. Run after install, after an upgrade, and before each lab session.
.DESCRIPTION
    Checks: package integrity (hashes), lab restrictions in the effective configuration, client certificate (when the transport is on), service (installed, running,
    delayed start, recovery), heartbeat freshness, and that the Explorer and certification tool are present. -PassThru returns the result objects.
#>
[CmdletBinding()]
param(
    [string]$InstallPath = "${env:ProgramFiles(x86)}\ATM360\Lab",
    [string]$DataDirectory = "$env:ProgramData\ATM360",
    [string]$ServiceName = 'ATM360Agent',
    [int]$HeartbeatMaxAgeSeconds = 120,
    [switch]$Quiet,
    [switch]$PassThru,
    [switch]$Json
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '_AtmCommon.ps1')
$r = New-Object System.Collections.Generic.List[object]
function Add($id, $ok, $detail, [switch]$Warn) { $r.Add([pscustomobject]@{ Id = $id; Status = $(if ($ok) { 'PASS' } elseif ($Warn) { 'WARN' } else { 'FAIL' }); Detail = $detail }) }

$r.Add((Test-PackageIntegrity -Root $InstallPath))
foreach ($f in 'Agent\ATM360.Agent.exe', 'XfsExplorer\ATM360.XfsExplorer.UI.exe', 'VendorCertification\ATM360.VendorCertification.exe') { Add "FILE-$(Split-Path $f -Parent)" (Test-Path -LiteralPath (Join-Path $InstallPath $f)) $f }

$local = Join-Path $DataDirectory 'appsettings.Local.json'
$defaults = Join-Path $InstallPath 'Agent\appsettings.json'
if (Test-Path -LiteralPath $local) {
    $cfgJson = Get-Content -LiteralPath $local -Raw
    $defJson = if (Test-Path -LiteralPath $defaults) { Get-Content -LiteralPath $defaults -Raw } else { '{}' }
    foreach ($x in Test-LabConfiguration -Json $cfgJson -DefaultsJson $defJson) { $r.Add($x) }
    $cfg = $cfgJson | ConvertFrom-Json
    if ($cfg.PSObject.Properties.Name -contains 'Transport' -and $cfg.Transport.Enabled -eq $true -and (Get-Command Get-ChildItem -ErrorAction SilentlyContinue) -and (Test-Path Cert:\LocalMachine\My -ErrorAction SilentlyContinue)) {
        $cert = Get-ChildItem Cert:\LocalMachine\My | Where-Object Thumbprint -eq $cfg.Transport.CertificateThumbprint.ToUpper() | Select-Object -First 1
        if ($cert) { foreach ($x in Test-LabCertificate -Certificate $cert -TerminalId $cfg.Transport.TerminalId) { $r.Add($x) } } else { Add 'CERT-000' $false 'The configured client certificate is not in LocalMachine\My.' }
    }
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
elseif (-not $Quiet) { $fails = Write-Results $r; Write-Host $(if ($fails) { "$fails check(s) FAILED: this machine is not ready." } else { 'All checks passed.' }) }
if ($PassThru) { return $r }
if (@($r | Where-Object Status -eq 'FAIL').Count -gt 0) { exit 1 }
