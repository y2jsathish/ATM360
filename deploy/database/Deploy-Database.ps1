#Requires -Version 5.1
<#
.SYNOPSIS
    Creates or upgrades the ATM360 database from the scripts in the package (or in a repository checkout).

.DESCRIPTION
    Create  : runs 00..09 (first install), 11..30, 99, then deploy-sql\Create-DatabaseUsers.sql when logins are given, then Verify-Deployment.sql.
    Upgrade : takes a verified copy-only backup (the rollback point), runs only the re-runnable scripts 12..30, then 99 and Verify-Deployment.sql.
              Scripts 00..09 are never run again.
    Nothing here changes the database at application start-up. A DBA runs this, or a release pipeline running as a DBA-approved identity.
    Use -DryRun first: it prints every command and runs none.

    Create and Upgrade were executed against SQL Server 2022 (Linux container, Dev) in Phase S3; still run -DryRun first on a real server.

.EXAMPLE
    .\Deploy-Database.ps1 -Mode Create -Environment Lab -Server SQLLAB01 -DatabaseName ATM360 -DataPath 'D:\SQLData\' -LogPath 'L:\SQLLogs\' `
        -AgentSiteLogin 'CORP\svc-atm360-agent$' -UserSiteLogin 'CORP\svc-atm360-user$' -WorkerLogin 'CORP\svc-atm360-user$' -DryRun
.EXAMPLE
    .\Deploy-Database.ps1 -Mode Upgrade -Environment Production -Server SQLPRD01 -DatabaseName ATM360 -BackupFile 'D:\Backup\ATM360-pre-1.4.0.bak'
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('Create', 'Upgrade')][string]$Mode,
    [Parameter(Mandatory)][ValidateSet('Dev', 'Lab', 'Uat', 'Production')][string]$Environment,
    [Parameter(Mandatory)][string]$Server,
    [string]$DatabaseName = 'ATM360',
    [string]$DataPath,
    [string]$LogPath,
    [string]$BackupFile,
    [string]$AgentSiteLogin,
    [string]$UserSiteLogin,
    [string]$WorkerLogin,
    [ValidateSet('WINDOWS', 'EXISTING')][string]$LoginKind = 'WINDOWS',
    [switch]$IncludeDevSeed,
    [switch]$SkipBackup,
    [switch]$DevSmallFiles,
    [switch]$SkipAgentJobs,
    [switch]$SkipVerify,
    [switch]$TrustServerCertificate,
    [switch]$DryRun,
    [string]$SqlRoot,
    [string]$DeploySqlRoot,
    [string]$SqlCmd = 'sqlcmd',
    [string]$SqlUser,
    [string]$LogDirectory = (Join-Path (Get-Location) 'logs')
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '_Common.ps1')

Assert-EnvironmentRules -Environment $Environment -IncludeDevSeed:$IncludeDevSeed -SkipBackup:$SkipBackup -Mode $Mode -DevOnlyOptions:($SkipVerify) -TrustServerCertificate:$TrustServerCertificate -SmallFiles:$DevSmallFiles -NoAgentJobs:$SkipAgentJobs
$manifest = Get-Manifest (Join-Path $PSScriptRoot 'manifest.json')
$roots = Resolve-SqlRoots -ScriptRoot $PSScriptRoot -SqlRoot $SqlRoot -DeploySqlRoot $DeploySqlRoot

New-Item -ItemType Directory -Force -Path $LogDirectory | Out-Null
$journal = Join-Path $LogDirectory ("db-deploy-{0}-{1:yyyyMMddTHHmmssZ}.jsonl" -f $Mode.ToLower(), [DateTime]::UtcNow)
$common = @{ Server = $Server; DryRun = $DryRun; SqlCmd = $SqlCmd; SqlUser = $SqlUser; Journal = $journal; TrustServerCertificate = $TrustServerCertificate }
$vars = @{ DatabaseName = $DatabaseName }

function Run([string]$Folder, [string]$Name, [hashtable]$ExtraVars = @{}) {
    $v = $vars.Clone(); foreach ($k in $ExtraVars.Keys) { $v[$k] = $ExtraVars[$k] }
    Invoke-SqlFile @common -File (Join-Path $Folder $Name) -Variables $v
}

if ($Mode -eq 'Create') {
    if (-not $DataPath -or -not $LogPath) { throw 'Create needs -DataPath and -LogPath (existing folders on the SQL Server, with a trailing backslash). 00_Create_Database.sql pre-allocates about 46 GB of data and 4 GB of log; edit sizes first if that does not fit.' }
}
elseif (-not $SkipBackup) {
    if (-not $BackupFile) { throw 'Upgrade needs -BackupFile (a path on the SQL Server), or -SkipBackup in Dev or Lab only. The backup is the rollback point.' }
}

try {
    if ($Mode -eq 'Create') {
        foreach ($s in $manifest.scripts | Where-Object { $_.mode -eq 'FirstInstall' }) {
            if ($SkipAgentJobs -and $s.file -like '09_*') { Write-Host '[ATM360] Skipping 09_Agent_Jobs.sql (-SkipAgentJobs). Partition maintenance and retention will not run on their own.' -ForegroundColor Yellow; continue }
            $extra = @{}; $folder = $roots.Db; $file = $s.file
            if ($file -like '00_*') {
                $extra = @{ DataPath = $DataPath; LogPath = $LogPath }
                if ($DevSmallFiles) { $folder = Join-Path ([IO.Path]::GetTempPath()) "atm360-small-$([guid]::NewGuid().ToString('N'))"; New-Item -ItemType Directory -Path $folder | Out-Null; New-SmallFilesScript (Join-Path $roots.Db $file) (Join-Path $folder $file) }
            }
            Run $folder $file $extra
            if ($folder -ne $roots.Db) { Remove-Item -LiteralPath $folder -Recurse -Force -ErrorAction SilentlyContinue }
        }
    }
    elseif (-not $SkipBackup) { Run (Join-Path $PSScriptRoot 'sql') 'Backup-Database.sql' @{ BackupFile = $BackupFile } }
    foreach ($s in $manifest.scripts | Where-Object { $_.mode -eq 'Rerunnable' }) { Run $roots.Db $s.file }
    Run $roots.Db '99_Validate.sql'
}
catch {
    Write-Host ''
    Write-Host "[ATM360] The $Mode failed: $($_.Exception.Message)" -ForegroundColor Red
    if ($Mode -eq 'Upgrade' -and -not $SkipBackup) {
        Write-Host "[ATM360] Roll back with:  .\Rollback-Database.ps1 -Server $Server -DatabaseName $DatabaseName -BackupFile '$BackupFile' -ConfirmDatabaseName $DatabaseName   (stop all ATM360 sites first)" -ForegroundColor Yellow
    }
    elseif ($Mode -eq 'Create') {
        Write-Host '[ATM360] A failed Create leaves a partly built database. Drop it and start again; there is nothing to roll back to.' -ForegroundColor Yellow
    }
    throw
}

# Create-DatabaseUsers.sql is idempotent, so it also runs on an Upgrade when logins are given (resuming a half-finished install).
if ($AgentSiteLogin -and $UserSiteLogin -and $WorkerLogin) {
    Run $roots.Deploy 'Create-DatabaseUsers.sql' @{ LoginKind = $LoginKind; AgentSiteLogin = $AgentSiteLogin; UserSiteLogin = $UserSiteLogin; WorkerLogin = $WorkerLogin }
}
elseif ($Mode -eq 'Create' -and $Environment -ne 'Dev') {
    Write-Host '[ATM360] No logins given: run deploy-sql\Create-DatabaseUsers.sql before the sites start.' -ForegroundColor Yellow
}

if ($IncludeDevSeed) { Run $roots.Db '10_Sample_Data_DEV_ONLY.sql' }

if ($SkipVerify) { Write-Host '[ATM360] Skipping Verify-Deployment.sql (-SkipVerify, Dev only).' -ForegroundColor Yellow } else { Run $roots.Deploy 'Verify-Deployment.sql' }
Write-Host "[ATM360] $Mode finished. Journal: $journal$(if ($DryRun) { ' (dry run: nothing was executed)' })"
