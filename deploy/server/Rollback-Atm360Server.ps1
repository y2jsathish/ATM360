#Requires -Version 5.1
<#
.SYNOPSIS
    Points an ATM360 site back at an earlier release folder (default: the one before the current release) and recycles the pool. Files only.
.DESCRIPTION
    Releases are immutable and kept (Install-Atm360Server.ps1 -KeepReleases). The site configuration lives outside the release and is re-copied in, so a rollback
    keeps the current settings. The database is NOT rolled back here: upgrade scripts are additive, so the previous release runs against the new schema. Only
    restore the database (deploy\database\Rollback-Database.ps1) if the schema change itself is the problem, and then stop all sites first.
    -DryRun prints the plan. Not run on a Windows server by the environment that wrote it.
#>
[CmdletBinding(SupportsShouldProcess = $true)]
param([Parameter(Mandatory)][ValidateSet('User', 'Agent')][string]$Site, [string]$Version, [string]$SitesRoot = 'D:\ATM360\sites', [switch]$DryRun)
$ErrorActionPreference = 'Stop'
$root = Join-Path $SitesRoot $Site
$releases = @(Get-ChildItem (Join-Path $root 'releases') -Directory -ErrorAction SilentlyContinue | Sort-Object CreationTime -Descending)
if ($DryRun -and $releases.Count -eq 0) { Write-Host "[dry run] No releases under $root. Would repoint ATM360-$Site to the previous release and recycle ATM360-$Site."; return }
if ($releases.Count -lt 2 -and -not $Version) { throw "Fewer than two releases under $root; nothing to roll back to." }
$target = if ($Version) { $releases | Where-Object Name -eq $Version | Select-Object -First 1 } else { $releases[1] }
if (-not $target) { throw "Release '$Version' was not found under $root\releases." }
Write-Host "[ATM360 server] $(if ($DryRun) { '[dry run] ' })ATM360-$Site -> $($target.FullName); copy config from $root\config; recycle ATM360-$Site; wait for /health/ready"
if ($DryRun) { return }
if ($PSCmdlet.ShouldProcess("ATM360-$Site", "Point at release $($target.Name)")) {
    Import-Module WebAdministration
    Copy-Item (Join-Path $root 'config\appsettings.Production.json') -Destination $target.FullName -Force
    Set-ItemProperty "IIS:\Sites\ATM360-$Site" -Name physicalPath -Value $target.FullName
    Restart-WebAppPool "ATM360-$Site"
    Write-Host "[ATM360 server] ATM360-$Site now serves $($target.Name). Run Verify-Atm360Server.ps1."
}
