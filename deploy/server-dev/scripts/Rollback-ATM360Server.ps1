#Requires -Version 5.1
<#
.SYNOPSIS
    Rolls the ATM360 DEV server back: points a site at its previous release folder (files only), optionally restores the database from the backup the installer
    took, or removes the services.

.DESCRIPTION
    Three levels, smallest first. Releases are immutable folders; configuration lives outside them, so a code rollback keeps the settings.
      (default)             Site code: stop the service, repoint <InstallRoot>\<site>\current at the previous release (or -Version), start, wait for health.
      -RestoreDatabase      Also restore the database from -BackupFile with database\Rollback-Database.ps1. Destroys everything written since the backup. Stops BOTH sites
                            first and needs -ConfirmDatabaseName to equal the database name. Needed only if the SCHEMA change is the problem: the upgrade scripts are additive,
                            so the previous release runs against the new schema.
      -Uninstall            Stops and deletes both services and the firewall rules. Leaves files, certificates and the database alone (delete those by hand if you want).
    -DryRun prints the plan. NOT EXECUTED on Windows by the environment that wrote it.
.EXAMPLE
    .\Rollback-ATM360Server.ps1 -Site User -DryRun
    .\Rollback-ATM360Server.ps1 -Site Both -RestoreDatabase -BackupFile D:\Backup\ATM360-pre-1.4.0.bak -ConfirmDatabaseName ATM360
#>
[CmdletBinding()]
param(
    [ValidateSet('Agent', 'User', 'Both')][string]$Site = 'Both',
    [string]$Version,
    [string]$InstallRoot = 'C:\ATM360',
    [string]$PackagePath,
    [switch]$RestoreDatabase, [string]$BackupFile, [string]$ConfirmDatabaseName, [string]$SqlServer,
    [switch]$Uninstall,
    [switch]$DryRun
)
$ErrorActionPreference = 'Stop'
# $PSScriptRoot is empty inside a param() default in Windows PowerShell 5.1, so the default is set here.
if (-not $PackagePath) { $PackagePath = Split-Path $PSScriptRoot -Parent }
. (Join-Path $PSScriptRoot '_DevServerCommon.ps1')
$journal = Join-Path $InstallRoot 'logs/rollback.jsonl'
$sites = if ($Site -eq 'Both') { 'Agent', 'User' } else { , $Site }
$svc = @{ Agent = 'ATM360-AgentSite'; User = 'ATM360-UserSite' }
function Do-Step([string]$Text, [scriptblock]$Body) { Step $Text -DryRun:$DryRun; if (-not $DryRun) { & $Body; Write-Journal $journal 'ok' $Text } }
if (-not $script:IsWin -and -not $DryRun) { throw 'This script needs Windows Server.' }

if ($Uninstall) {
    foreach ($s in 'Agent', 'User') { Do-Step "stop and delete service $($svc[$s]); remove firewall rule 'ATM360 $s site'" { if (Get-Service $svc[$s] -ErrorAction SilentlyContinue) { Stop-Service $svc[$s] -Force; & sc.exe delete $svc[$s] | Out-Null }; Remove-NetFirewallRule -DisplayName "ATM360 $s site" -ErrorAction SilentlyContinue } }
    Step "Files under $InstallRoot, certificates and the database were NOT touched." -DryRun:$DryRun; return
}
if ($RestoreDatabase) {
    if (-not $BackupFile -or -not $SqlServer) { throw '-RestoreDatabase needs -BackupFile and -SqlServer.' }
    $state = if (Test-Path (Join-Path $InstallRoot 'install-state.json')) { Read-Json (Join-Path $InstallRoot 'install-state.json') } else { $null }
    $db = if ($state) { [string]$state.database } else { 'ATM360' }
    if ($ConfirmDatabaseName -ne $db) { throw "-ConfirmDatabaseName must be '$db' (the database that will be overwritten)." }
    $sites = 'Agent', 'User'
    foreach ($s in $sites) { Do-Step "stop $($svc[$s]) before the restore" { if (Get-Service $svc[$s] -ErrorAction SilentlyContinue) { Stop-Service $svc[$s] -Force } } }
    Step "restore $db on $SqlServer from $BackupFile (Rollback-Database.ps1)" -DryRun:$DryRun
    if (-not $DryRun) { & (Join-Path $PackagePath 'database/Rollback-Database.ps1') -Server $SqlServer -DatabaseName $db -BackupFile $BackupFile -ConfirmDatabaseName $ConfirmDatabaseName }
}
foreach ($s in $sites) {
    $root = Join-Path $InstallRoot ($s.ToLower()); $cur = Join-Path $root 'current'
    $releases = @(Get-ChildItem (Join-Path $root 'releases') -Directory -ErrorAction SilentlyContinue | Sort-Object CreationTime -Descending)
    if ($releases.Count -eq 0) { if ($DryRun) { Step "[$s] no releases found under $root; would repoint 'current' to the previous release" -DryRun; continue }; throw "No releases under $root." }
    $target = if ($Version) { $releases | Where-Object Name -eq $Version | Select-Object -First 1 } else { $releases | Select-Object -Skip 1 -First 1 }
    if (-not $target) { throw "[$s] nothing to roll back to ($(if ($Version) { "release '$Version' not found" } else { 'fewer than two releases' }))." }
    Do-Step "[$s] stop $($svc[$s]); $cur -> $($target.FullName); copy config; start; wait for health" {
        if (Get-Service $svc[$s] -ErrorAction SilentlyContinue) { Stop-Service $svc[$s] -Force }
        if (Test-Path $cur) { cmd /c rmdir `"$cur`" | Out-Null }
        cmd /c mklink /J `"$cur`" `"$($target.FullName)`" | Out-Null
        Copy-Item (Join-Path $InstallRoot "config/$($s.ToLower())/appsettings.Production.json") $target.FullName -Force
        Copy-Item (Join-Path $InstallRoot "config/$($s.ToLower())/appsettings.Production.json") (Join-Path $target.FullName 'appsettings.Development.json') -Force
        Start-Service $svc[$s] }
}
if (-not $DryRun) { Write-Host '[ATM360 dev server] Rolled back. Run scripts\Verify-ATM360Server.ps1.' -ForegroundColor Green }
