#Requires -Version 5.1
<#
.SYNOPSIS
    Read-only validation: db\99_Validate.sql (structure) and deploy-sql\Verify-Deployment.sql (roles, jobs, seed, freshness). Run after every deploy and upgrade.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Server,
    [string]$DatabaseName = 'ATM360',
    [switch]$DryRun,
    [string]$SqlRoot,
    [string]$DeploySqlRoot,
    [string]$SqlCmd = 'sqlcmd',
    [string]$SqlUser
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '_Common.ps1')
$roots = Resolve-SqlRoots -ScriptRoot $PSScriptRoot -SqlRoot $SqlRoot -DeploySqlRoot $DeploySqlRoot
$p = @{ Server = $Server; DryRun = $DryRun; SqlCmd = $SqlCmd; SqlUser = $SqlUser; Variables = @{ DatabaseName = $DatabaseName } }
Invoke-SqlFile @p -File (Join-Path $roots.Db '99_Validate.sql')
Invoke-SqlFile @p -File (Join-Path $roots.Deploy 'Verify-Deployment.sql')
Write-Host '[ATM360] Validation finished. Any FAIL row above (or a sqlcmd error) means do not go live.'
