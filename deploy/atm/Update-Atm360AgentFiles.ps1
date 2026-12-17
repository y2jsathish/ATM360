#Requires -Version 5.1
<#
.SYNOPSIS
    Replaces the files of an installed ATM360 agent with a newer build, keeps a backup, and puts the old files back if the new agent does not start.

.DESCRIPTION
    For a lab ATM that already runs ATM360Agent. It touches only the program folder (default C:\Program Files (x86)\ATM360\Agent). Settings (appsettings*.json in the program folder, and those in
    C:\ProgramData\ATM360 (appsettings.Local.json, journal, checkpoints) are NOT replaced, so queued events and the configuration survive.
    Steps: stop the service, copy the program folder to <folder>.backup-<time>, copy the new files over it, optionally set Transport.RevocationCheck in
    appsettings.Local.json, run --validate-config, start the service and wait until it is Running; on any failure the backup is restored and the service restarted.
    -SetRevocationNoCheck is for a LAB whose private CA publishes no revocation list (Transport.RevocationCheck = NoCheck). The agent still validates the chain,
    the host name and the expiry. Never use it in production, where the default (Online) must stay.
.EXAMPLE
    powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\Update-Atm360AgentFiles.ps1 -SourcePath .\agent -SetRevocationNoCheck
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$SourcePath,
    [string]$InstallPath = "${env:ProgramFiles(x86)}\ATM360\Agent",
    [string]$ServiceName = 'ATM360Agent',
    [string]$LocalConfig = (Join-Path $env:ProgramData 'ATM360\appsettings.Local.json'),
    [switch]$SetRevocationNoCheck
)
$ErrorActionPreference = 'Stop'
if (-not ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'Run this from an elevated (Administrator) PowerShell.' }
$SourcePath = (Resolve-Path -LiteralPath $SourcePath).Path
if (-not (Test-Path -LiteralPath (Join-Path $SourcePath 'ATM360.Agent.exe'))) { throw "ATM360.Agent.exe not found in $SourcePath." }
if (-not (Test-Path -LiteralPath (Join-Path $InstallPath 'ATM360.Agent.exe'))) { throw "No installed agent found at $InstallPath (use -InstallPath)." }
$svc = Get-Service $ServiceName -ErrorAction Stop
$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$backup = "$InstallPath.backup-$stamp"; $cfgBackup = $null
$oldVer = (Get-Item (Join-Path $InstallPath 'ATM360.Agent.exe')).VersionInfo.ProductVersion
$newVer = (Get-Item (Join-Path $SourcePath 'ATM360.Agent.exe')).VersionInfo.ProductVersion
Write-Host "Agent $oldVer -> $newVer; backup: $backup"

function Copy-Tree([string]$From, [string]$To, [string[]]$ExcludeFiles = @()) {
    $xf = if ($ExcludeFiles) { @('/XF') + $ExcludeFiles } else { @() }
    & robocopy.exe $From $To /E /R:2 /W:2 /NFL /NDL /NJH /NJS /NP @xf | Out-Null
    if ($LASTEXITCODE -ge 8) { throw "robocopy $From -> $To failed (exit $LASTEXITCODE)." }
    $global:LASTEXITCODE = 0
}
function Stop-Agent { if ((Get-Service $ServiceName).Status -ne 'Stopped') { Stop-Service $ServiceName -Force; (Get-Service $ServiceName).WaitForStatus('Stopped', [TimeSpan]::FromSeconds(60)) } }
function Start-Agent {
    # the first start of freshly copied files can be slow (antivirus scan); retry like the server installer does
    foreach ($i in 1..3) {
        try { Start-Service $ServiceName -ErrorAction Stop } catch { Write-Host "  start attempt $i of 3: $($_.Exception.Message)" -ForegroundColor Yellow }
        foreach ($t in 1..30) { Start-Sleep -Seconds 2; if ((Get-Service $ServiceName).Status -eq 'Running') { Start-Sleep -Seconds 5; if ((Get-Service $ServiceName).Status -eq 'Running') { return $true } } }
    }
    $false
}

try {
    Stop-Agent
    Copy-Tree $InstallPath $backup
    Copy-Tree $SourcePath $InstallPath -ExcludeFiles 'appsettings*.json'   # site settings in the program folder are never replaced
    if ($SetRevocationNoCheck) {
        if (Test-Path -LiteralPath $LocalConfig) { $cfgBackup = "$LocalConfig.bak-$stamp"; Copy-Item $LocalConfig $cfgBackup -Force; $j = Get-Content $LocalConfig -Raw | ConvertFrom-Json } else { throw "$LocalConfig not found; run ATM360-AtmCheck.exe --setup first." }
        if (-not $j.PSObject.Properties['Transport']) { throw 'appsettings.Local.json has no Transport block; run ATM360-AtmCheck.exe --setup first.' }
        $j.Transport | Add-Member -NotePropertyName RevocationCheck -NotePropertyValue 'NoCheck' -Force
        $j | ConvertTo-Json -Depth 10 | Set-Content $LocalConfig -Encoding utf8
        Write-Host 'Transport.RevocationCheck = NoCheck (LAB ONLY; chain, host name and expiry are still validated).'
    }
    $v = & (Join-Path $InstallPath 'ATM360.Agent.exe') --validate-config 2>&1
    if ($LASTEXITCODE -ne 0) { throw "--validate-config failed: $($v -join ' ')" }
    Write-Host "validate-config: $($v -join ' ')"
    if (-not (Start-Agent)) { throw "$ServiceName did not reach Running." }
    Write-Host "Updated. $ServiceName is running agent $newVer. Backup kept at $backup (delete it when you are satisfied)." -ForegroundColor Green
}
catch {
    Write-Host "FAILED: $($_.Exception.Message)" -ForegroundColor Red
    Write-Host 'Restoring the previous files...' -ForegroundColor Yellow
    try {
        Stop-Agent
        if (Test-Path -LiteralPath $backup) { Copy-Tree $backup $InstallPath }
        if ($cfgBackup -and (Test-Path -LiteralPath $cfgBackup)) { Copy-Item $cfgBackup $LocalConfig -Force }
        $ok = Start-Agent
        Write-Host $(if ($ok) { 'Previous version restored and running.' } else { 'Previous files restored but the service is not Running; check the Application event log.' })
    } catch { Write-Host "Restore failed: $($_.Exception.Message). Backup folder: $backup" -ForegroundColor Red }
    exit 1
}
