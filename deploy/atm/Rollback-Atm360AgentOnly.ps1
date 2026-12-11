#Requires -Version 5.1
<#
.SYNOPSIS
    Returns the ATM to the Agent version that was installed before the last Install-Atm360AgentOnly.ps1 run (or removes the product after a failed first install).

.DESCRIPTION
    Uses $DataDirectory\rollback\agent-only-state.json: the previous version, its MSI (kept in $DataDirectory\installers\<version>) and the previous site configuration.
    Steps: stop the service, uninstall the current MSI (data, logs and the event journal are kept), install the previous MSI, restore the configuration, re-apply the
    service settings, start, verify. The Windows Installer blocks downgrades by design, so the current version is uninstalled first.
    -Automatic is used by the installer after a failed health check (no prompt). -DryRun prints the plan. Not run on Windows by the environment that wrote it.
#>
[CmdletBinding(SupportsShouldProcess = $true)]
param(
    [string]$InstallPath = "${env:ProgramFiles(x86)}\ATM360\Agent",
    [string]$DataDirectory = "$env:ProgramData\ATM360",
    [string]$ServiceName = 'ATM360Agent',
    [switch]$Automatic,
    [switch]$DryRun
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '_AgentOnlyCommon.ps1')
$stateFile = Join-Path $DataDirectory 'rollback\agent-only-state.json'
$state = if (Test-Path -LiteralPath $stateFile) { Get-Content -LiteralPath $stateFile -Raw | ConvertFrom-Json } else { $null }
$logs = Join-Path $DataDirectory 'logs'
$stamp = [DateTime]::UtcNow.ToString('yyyyMMddTHHmmssZ')

if ($DryRun) {
    Step "stop service $ServiceName" -DryRun
    Step 'msiexec /x (current product code from the registry), data kept' -DryRun
    if ($state -and $state.previousMsi) { Step "msiexec /i $($state.previousMsi)" -DryRun; Step "restore configuration from $($state.configBackup)" -DryRun; Step 'service settings, start, Verify-Atm360AgentOnly.ps1' -DryRun }
    else { Step 'no previous version recorded: the product is removed and the ATM is left without the ATM360 Agent' -DryRun }
    return
}
if (-not ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'Run as administrator.' }
if (-not $Automatic -and -not $PSCmdlet.ShouldProcess($env:COMPUTERNAME, "Roll back ATM360 Agent to $(if ($state) { $state.previousVersion } else { 'nothing (remove)' })")) { return }

$svc = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
if ($svc -and $svc.Status -ne 'Stopped') { Step 'Stopping the service (it drains its event queue first)'; Stop-Service -Name $ServiceName -Force; $svc.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(60)) }

$entry = Get-ChildItem 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall', 'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall' -ErrorAction SilentlyContinue |
    Get-ItemProperty | Where-Object { $_.PSObject.Properties.Name -contains 'DisplayName' -and $_.DisplayName -eq 'ATM360 Agent' } | Select-Object -First 1
if ($entry) { Step "Uninstalling $($entry.DisplayVersion)"; New-Item -ItemType Directory -Force -Path $logs | Out-Null; Invoke-Msi @('/x', $entry.PSChildName) (Join-Path $logs "agent-msi-uninstall-$stamp.log") }

if ($state -and $state.previousMsi -and (Test-Path -LiteralPath $state.previousMsi)) {
    Step "Installing the previous version $($state.previousVersion)"
    Invoke-Msi @('/i', "`"$($state.previousMsi)`"") (Join-Path $logs "agent-msi-rollback-$stamp.log")
    if ($state.configBackup -and (Test-Path -LiteralPath $state.configBackup)) { Copy-Item -LiteralPath $state.configBackup -Destination (Join-Path $DataDirectory 'appsettings.Local.json') -Force; Step 'Restored the previous site configuration' }
    Set-AgentServiceConfiguration -ServiceName $ServiceName
    Start-Service -Name $ServiceName
    Start-Sleep -Seconds 10
    & (Join-Path $PSScriptRoot 'Verify-Atm360AgentOnly.ps1') -InstallPath $InstallPath -DataDirectory $DataDirectory
}
else {
    Write-Warning 'No previous version was recorded (a first install failed) or its MSI is missing. The product has been removed; data and logs are kept in the data directory.'
}
