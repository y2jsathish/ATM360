#Requires -Version 5.1
<#
.SYNOPSIS
    Returns the ATM to the Agent version that was installed before the last Install-Atm360AgentOnly.ps1 run (or removes the product after a failed first install).

.DESCRIPTION
    Uses $DataDirectory\rollback\agent-only-state.json: the previous version, its MSI (kept in $DataDirectory\installers\<version>) and the previous site configuration.
    Steps: stop the service, uninstall the current MSI (data, logs and the event journal are kept), install the previous MSI, restore the configuration, re-apply the
    service settings, start, verify. The Windows Installer blocks downgrades by design, so the current version is uninstalled first.
    The rollback artifacts are checked BEFORE anything is changed: if the previous MSI is missing or unreadable, the current version stays installed and the script
    stops with the reason (an ATM without an Agent is worse than an ATM with the new one). After a failed FIRST install the product is removed, a leftover service
    registration is deleted, and the written site file is kept as evidence (rollback\failed-appsettings.Local.<stamp>.json) instead of staying active.
    -Automatic is used by the installer after a failed stage (no prompt). -DryRun prints the plan. Logs and the event journal are never deleted.
#>
[CmdletBinding(SupportsShouldProcess = $true)]
param(
    [string]$InstallPath = "${env:ProgramFiles(x86)}\ATM360\Agent",
    [string]$DataDirectory = "$env:ProgramData\ATM360",
    [string]$ServiceName = 'ATM360Agent',
    [string]$FailedConfigStamp,
    [switch]$Automatic,
    [switch]$DryRun
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '_AgentOnlyCommon.ps1')
$InstallPath = Resolve-AbsolutePath $InstallPath; $DataDirectory = Resolve-AbsolutePath $DataDirectory
$stateFile = Join-Path $DataDirectory 'rollback\agent-only-state.json'
$state = if (Test-Path -LiteralPath $stateFile) { Get-Content -LiteralPath $stateFile -Raw | ConvertFrom-Json } else { $null }
$logs = Join-Path $DataDirectory 'logs'
$stamp = if ($FailedConfigStamp) { $FailedConfigStamp } else { [DateTime]::UtcNow.ToString('yyyyMMddTHHmmssZ') }
function Prop($o, [string]$n) { if ($null -ne $o -and $o.PSObject.Properties[$n]) { $o.PSObject.Properties[$n].Value } else { $null } }
$prevVersion = Prop $state 'previousVersion'; $prevMsi = Prop $state 'previousMsi'; $cfgBackup = Prop $state 'configBackup'

if ($DryRun) {
    Step "stop service $ServiceName" -DryRun
    if ($prevVersion -and $prevMsi) { Step "check the previous MSI first: $prevMsi (if it is missing or unreadable nothing is changed)" -DryRun }
    Step 'msiexec /x (current product code from the registry), data kept' -DryRun
    if ($prevVersion -and $prevMsi) { Step "msiexec /i $prevMsi" -DryRun; Step "restore configuration from $cfgBackup" -DryRun; Step 'service settings, start, Verify-Atm360AgentOnly.ps1' -DryRun }
    else { Step 'no previous version recorded: the product is removed, a leftover service registration is deleted, and the ATM is left without the ATM360 Agent' -DryRun }
    return
}
if (-not ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'Run as administrator.' }
if (-not $Automatic -and -not $PSCmdlet.ShouldProcess($env:COMPUTERNAME, "Roll back ATM360 Agent to $(if ($prevVersion) { $prevVersion } else { 'nothing (remove)' })")) { return }

# 0. Check the artifacts before touching anything.
if ($prevVersion) {
    $why = $null
    if (-not $prevMsi) { $why = "the state file names version $prevVersion but no MSI for it (it was not kept)" }
    else { $t = Test-MsiPackage -Path $prevMsi; if (-not $t.Ok) { $why = "the previous MSI is unusable: $($t.Reason)" } }
    if ($why) { throw "ROLLBACK NOT POSSIBLE: $why. Nothing was changed; the current version ($(Get-InstalledAgentOnlyVersion)) stays installed. Reinstall a known good MSI with Install-Atm360AgentOnly.ps1." }
}

New-Item -ItemType Directory -Force -Path $logs, (Join-Path $DataDirectory 'rollback') | Out-Null
$local = Join-Path $DataDirectory 'appsettings.Local.json'
$failedCopy = Join-Path $DataDirectory "rollback\failed-appsettings.Local.$stamp.json"
if (Test-Path -LiteralPath $local) { Copy-Item -LiteralPath $local -Destination $failedCopy -Force; Step "Kept the configuration of the failed attempt as $failedCopy" }

$svc = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
if ($svc -and $svc.Status -ne 'Stopped') { Step 'Stopping the service (it drains its event queue first)'; Stop-Service -Name $ServiceName -Force; $svc.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(60)) }

$entry = Get-ChildItem 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall', 'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall' -ErrorAction SilentlyContinue |
    Get-ItemProperty | Where-Object { $_.PSObject.Properties.Name -contains 'DisplayName' -and $_.DisplayName -eq 'ATM360 Agent' } | Select-Object -First 1
if ($entry) { Step "Uninstalling $($entry.DisplayVersion)"; $null = Invoke-Msi @('/x', $entry.PSChildName) (Join-Path $logs "agent-msi-uninstall-$stamp.log") }

if ($prevVersion) {
    Step "Installing the previous version $prevVersion"
    $null = Invoke-Msi @('/i', $prevMsi) (Join-Path $logs "agent-msi-rollback-$stamp.log")
    if ($cfgBackup -and (Test-Path -LiteralPath $cfgBackup)) { Copy-Item -LiteralPath $cfgBackup -Destination $local -Force; Step 'Restored the previous site configuration' }
    elseif (Test-Path -LiteralPath $local) { Remove-Item -LiteralPath $local -Force; Step 'The previous version had no site configuration: the failed attempt''s file was removed from the active path' }
    Set-AgentServiceConfiguration -ServiceName $ServiceName
    Start-Service -Name $ServiceName
    $now = Get-InstalledAgentOnlyVersion
    if ($now -ne $prevVersion) { throw "ROLLBACK FAILED: version $prevVersion was reinstalled but the registry says '$now'. Check $logs." }
    $deadline = (Get-Date).AddSeconds(60)
    do { Start-Sleep -Seconds 3; $res = @(& (Join-Path $PSScriptRoot 'Verify-Atm360AgentOnly.ps1') -InstallPath $InstallPath -DataDirectory $DataDirectory -Quiet -PassThru) } while ((Get-Date) -lt $deadline -and @($res | Where-Object { $_.Level -eq 1 -and $_.Status -eq 'FAIL' }).Count -gt 0)
    $null = Write-Results $res
    if (@($res | Where-Object { $_.Level -eq 1 -and $_.Status -eq 'FAIL' }).Count -gt 0) { throw "ROLLBACK FAILED: version $prevVersion is installed again but installation health (level 1) fails. See the lines above and $logs." }
    Step "Rolled back to $prevVersion."
}
else {
    # a failed first install: nothing to go back to, so make sure nothing half-installed is left behind
    if (Test-Path -LiteralPath $local) { Remove-Item -LiteralPath $local -Force }
    $left = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
    if ($left) {
        Write-Warning "The service $ServiceName is still registered after the uninstall (a stale registration). Deleting it."
        & sc.exe delete $ServiceName | Out-Null
        $until = (Get-Date).AddSeconds(20)
        while ((Get-Service -Name $ServiceName -ErrorAction SilentlyContinue) -and (Get-Date) -lt $until) { Start-Sleep -Seconds 1 }
        if (Get-Service -Name $ServiceName -ErrorAction SilentlyContinue) { throw "ROLLBACK FAILED: the service $ServiceName is still registered (it is marked for deletion; a restart completes it). Logs: $logs." }
    }
    if (Get-InstalledAgentOnlyVersion) { throw 'ROLLBACK FAILED: the product is still registered after the uninstall.' }
    Write-Warning 'No previous version was recorded (a first install failed). The product has been removed and the service registration is gone; logs, the journal and the failed attempt''s configuration are kept in the data directory.'
}
