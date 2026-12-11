#Requires -Version 5.1
<#
.SYNOPSIS
    Rolls the ATM360 database back to the backup taken before an upgrade. DESTRUCTIVE: data written since the backup is lost.

.DESCRIPTION
    The upgrade scripts only add objects, so there are no "down" scripts. Rollback is a restore. Stop every ATM360 site, worker and agent site first,
    and match the application version to the restored schema (see RUNBOOK.md). -ConfirmDatabaseName must repeat the database name.
    Not executed against SQL Server from the environment that wrote it. Rehearse it on UAT before you need it.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Server,
    [string]$DatabaseName = 'ATM360',
    [Parameter(Mandatory)][string]$BackupFile,
    [Parameter(Mandatory)][string]$ConfirmDatabaseName,
    [switch]$DryRun,
    [string]$SqlCmd = 'sqlcmd',
    [string]$SqlUser,
    [string]$LogDirectory = (Join-Path (Get-Location) 'logs')
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '_Common.ps1')
if ($ConfirmDatabaseName -ne $DatabaseName) { throw 'ConfirmDatabaseName does not match DatabaseName. Nothing was restored.' }
New-Item -ItemType Directory -Force -Path $LogDirectory | Out-Null
$journal = Join-Path $LogDirectory ("db-rollback-{0:yyyyMMddTHHmmssZ}.jsonl" -f [DateTime]::UtcNow)
Invoke-SqlFile -Server $Server -File (Join-Path $PSScriptRoot 'sql\Restore-Database.sql') -DryRun:$DryRun -SqlCmd $SqlCmd -SqlUser $SqlUser -Journal $journal `
    -Variables @{ DatabaseName = $DatabaseName; BackupFile = $BackupFile; ConfirmDatabaseName = $ConfirmDatabaseName }
Write-Host '[ATM360] Restored. Next: run Validate-Database.ps1, then start the sites on the application version that matches this schema.'
