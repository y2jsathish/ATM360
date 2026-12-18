#Requires -Version 5.1
<#
.SYNOPSIS
    Points a site back at its previous release folder (files only). Same effect as scripts\Rollback-ATM360Server.ps1 of the server package, kept here so this package is self-contained.
.DESCRIPTION
    Stops the service, repoints <InstallRoot>\<site>\current at the previous release (or -Version), starts it, waits for /health/ready.
    The database, certificates, keys and ports are not touched. The new endpoints disappear and the portal shows "API older than portal" again; nothing else changes.
    NOT EXECUTED on Windows by the environment that wrote it. Use -DryRun first.
#>
[CmdletBinding()]
param(
    [ValidateSet('User', 'Agent', 'Both')][string]$Site = 'User',
    [string]$Version, [string]$InstallRoot = 'C:\ATM360', [string]$HostName = [Environment]::MachineName,
    [int]$AgentPort = 5001, [int]$UserPort = 5002, [int]$HealthTimeoutSeconds = 90, [switch]$DryRun
)
$ErrorActionPreference = 'Stop'
$isWin = ($PSVersionTable.PSVersion.Major -lt 6) -or $IsWindows
$svc = @{ Agent = 'ATM360-AgentSite'; User = 'ATM360-UserSite' }; $port = @{ Agent = $AgentPort; User = $UserPort }
$sites = switch ($Site) { 'Both' { 'User', 'Agent' } default { , $Site } }
if (-not $isWin -and -not $DryRun) { throw 'This script needs Windows Server.' }
foreach ($s in $sites) {
    $root = Join-Path $InstallRoot ($s.ToLower()); $cur = Join-Path $root 'current'; $name = $svc[$s]
    $releases = @(Get-ChildItem (Join-Path $root 'releases') -Directory -ErrorAction SilentlyContinue | Sort-Object CreationTime -Descending)
    if ($releases.Count -eq 0 -and $DryRun) { Write-Host "[ATM360 api rollback] [dry run] [$s] no releases found under $root"; continue }
    $target = if ($Version) { $releases | Where-Object Name -eq $Version | Select-Object -First 1 } else { $releases | Select-Object -Skip 1 -First 1 }
    if (-not $target) { throw "[$s] nothing to roll back to." }
    Write-Host "[ATM360 api rollback] $(if ($DryRun) { '[dry run] ' })[$s] $cur -> $($target.FullName), restart $name"
    if ($DryRun) { continue }
    Stop-Service $name -Force -ErrorAction SilentlyContinue
    if (Test-Path $cur) { cmd /c rmdir `"$cur`" | Out-Null }
    cmd /c mklink /J `"$cur`" `"$($target.FullName)`" | Out-Null
    Start-Service $name
    $ok = $false; $deadline = (Get-Date).AddSeconds($HealthTimeoutSeconds)
    while (-not $ok -and (Get-Date) -lt $deadline) { try { $ok = (Invoke-WebRequest -Uri "https://${HostName}:$($port[$s])/health/ready" -UseBasicParsing -TimeoutSec 5).StatusCode -eq 200 } catch { Start-Sleep -Seconds 3 } }
    if (-not $ok) { throw "[$s] rolled back but /health/ready did not answer 200 within $HealthTimeoutSeconds s." }
    Write-Host "[ATM360 api rollback] [$s] healthy on $($target.Name)." -ForegroundColor Green
}
