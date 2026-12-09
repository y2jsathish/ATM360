#Requires -Version 5.1
#Requires -RunAsAdministrator
<#
.SYNOPSIS
    Removes the ATM360 Agent service. Data (logs, journal, local settings) is kept unless -RemoveData is given.
#>
[CmdletBinding()]
param(
    [string]$InstallPath = "${env:ProgramFiles(x86)}\ATM360\Agent",
    [string]$DataDirectory = "$env:ProgramData\ATM360",
    [string]$ServiceName = 'ATM360Agent',
    [switch]$RemoveData,
    [switch]$RemoveEventSource
)

$ErrorActionPreference = 'Stop'
$svc = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
if ($svc) {
    if ($svc.Status -ne 'Stopped') {
        Write-Host '[ATM360] Stopping the service (it drains its event queue first)'
        Stop-Service -Name $ServiceName -Force
        $svc.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(60))
    }
    & sc.exe delete $ServiceName | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "sc.exe delete failed ($LASTEXITCODE)." }
    Write-Host "[ATM360] Service $ServiceName removed."
} else {
    Write-Host "[ATM360] Service $ServiceName is not installed."
}

if (Test-Path -LiteralPath $InstallPath) { Remove-Item -LiteralPath $InstallPath -Recurse -Force }
if ($RemoveData -and (Test-Path -LiteralPath $DataDirectory)) {
    Remove-Item -LiteralPath $DataDirectory -Recurse -Force
    Write-Host "[ATM360] Removed $DataDirectory"
} else {
    Write-Host "[ATM360] Kept $DataDirectory (use -RemoveData to delete logs, journal and local settings)."
}
if ($RemoveEventSource -and [System.Diagnostics.EventLog]::SourceExists('ATM360 Agent')) {
    Remove-EventLog -Source 'ATM360 Agent'
}
