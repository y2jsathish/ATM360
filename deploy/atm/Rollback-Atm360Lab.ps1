#Requires -Version 5.1
<#
.SYNOPSIS
    Returns the lab machine to the version that was installed before the last Install-Atm360Lab.ps1 run (or removes the product after a failed first install).

.DESCRIPTION
    Uses $DataDirectory\rollback\state.json, written by the installer: the previous version, its MSI (kept in $DataDirectory\installers\<version>), the previous
    site configuration and, for installs from a staged tree, a copy of the previous files. Steps: stop the service, uninstall the current MSI (data, logs and the
    event journal are kept), install the previous MSI, restore the configuration, re-apply service settings, start, verify.
    The Windows Installer blocks downgrades by design, so the current version is uninstalled first.
    -Automatic is used by the installer after a failed health check (no prompt). -DryRun prints the plan.
    Not run on a Windows machine by the environment that wrote it. Rehearse it on a spare lab machine before you rely on it.
#>
[CmdletBinding(SupportsShouldProcess = $true)]
param(
    [string]$InstallPath = "${env:ProgramFiles(x86)}\ATM360\Lab",
    [string]$DataDirectory = "$env:ProgramData\ATM360",
    [string]$ServiceName = 'ATM360Agent',
    [switch]$Automatic,
    [switch]$DryRun
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '_AtmCommon.ps1')
$stateFile = Join-Path $DataDirectory 'rollback\state.json'
$state = if (Test-Path -LiteralPath $stateFile) { Get-Content -LiteralPath $stateFile -Raw | ConvertFrom-Json } else { $null }
$logs = Join-Path $DataDirectory 'logs'
$stamp = [DateTime]::UtcNow.ToString('yyyyMMddTHHmmssZ')

if ($DryRun) {
    Step "stop service $ServiceName" -DryRun
    Step 'msiexec /x (current product code from the registry), data kept' -DryRun
    if ($state -and $state.previousMsi) { Step "msiexec /i $($state.previousMsi)" -DryRun; Step "restore configuration from $($state.configBackup)" -DryRun; Step 'service settings, start, Verify-Atm360Lab.ps1' -DryRun }
    elseif ($state -and $state.filesBackup) { Step "restore files from $($state.filesBackup)" -DryRun }
    else { Step 'no previous version recorded: the product is removed and the machine is left without ATM360 Lab' -DryRun }
    return
}
if (-not ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'Run as administrator.' }
if (-not $Automatic -and -not $PSCmdlet.ShouldProcess($env:COMPUTERNAME, "Roll back ATM360 Lab to $(if ($state) { $state.previousVersion } else { 'nothing (remove)' })")) { return }

$svc = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
if ($svc -and $svc.Status -ne 'Stopped') { Step 'Stopping the service (it drains its event queue first)'; Stop-Service -Name $ServiceName -Force; $svc.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(60)) }

# current product: find its uninstall entry by name
$entry = Get-ChildItem 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall', 'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall' -ErrorAction SilentlyContinue |
    Get-ItemProperty | Where-Object { $_.PSObject.Properties.Name -contains 'DisplayName' -and $_.DisplayName -eq 'ATM360 Lab' } | Select-Object -First 1
if ($entry) { Step "Uninstalling $($entry.DisplayVersion)"; $null = Invoke-Msi @('/x', $entry.PSChildName) (Join-Path $logs "msi-uninstall-$stamp.log") }

if ($state -and $state.previousMsi -and (Test-Path -LiteralPath $state.previousMsi)) {
    Step "Installing the previous version $($state.previousVersion)"
    $null = Invoke-Msi @('/i', $($state.previousMsi)) (Join-Path $logs "msi-rollback-$stamp.log")
    if ($state.configBackup -and (Test-Path -LiteralPath $state.configBackup)) { Copy-Item -LiteralPath $state.configBackup -Destination (Join-Path $DataDirectory 'appsettings.Local.json') -Force; Step 'Restored the previous site configuration' }
    Set-AgentServiceConfiguration -ServiceName $ServiceName
    Start-Service -Name $ServiceName
    Start-Sleep -Seconds 10
    & (Join-Path $PSScriptRoot 'Verify-Atm360Lab.ps1') -InstallPath $InstallPath -DataDirectory $DataDirectory
}
elseif ($state -and $state.filesBackup -and (Test-Path -LiteralPath $state.filesBackup)) {
    Step 'Restoring the previous files'
    if (Test-Path -LiteralPath $InstallPath) { Remove-Item -LiteralPath $InstallPath -Recurse -Force }
    Copy-Item -LiteralPath $state.filesBackup -Destination $InstallPath -Recurse
    if ($state.configBackup) { Copy-Item -LiteralPath $state.configBackup -Destination (Join-Path $DataDirectory 'appsettings.Local.json') -Force }
    Write-Warning 'The service was not re-created from files: run Install-Atm360Agent.ps1 from the restored Agent folder, then Verify-Atm360Lab.ps1.'
}
else {
    Write-Warning 'No previous version was recorded (a first install failed). The product has been removed; data and logs are kept in the data directory.'
}
