#Requires -Version 5.1
#Requires -RunAsAdministrator
<#
.SYNOPSIS
    Removes the ATM360 lab package (service and files). Logs, the event journal and the local settings are kept unless -RemoveData is given.
    Does not touch certificates, the ATM application or the XFS layer.
#>
[CmdletBinding()]
param([string]$DataDirectory = "$env:ProgramData\ATM360", [string]$ServiceName = 'ATM360Agent', [switch]$RemoveData)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '_AtmCommon.ps1')
$svc = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
if ($svc -and $svc.Status -ne 'Stopped') { Stop-Service -Name $ServiceName -Force; $svc.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(60)) }
$entry = Get-ChildItem 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall', 'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall' -ErrorAction SilentlyContinue |
    Get-ItemProperty | Where-Object { $_.PSObject.Properties.Name -contains 'DisplayName' -and $_.DisplayName -eq 'ATM360 Lab' } | Select-Object -First 1
if ($entry) { New-Item -ItemType Directory -Force -Path (Join-Path $DataDirectory 'logs') | Out-Null; $null = Invoke-Msi @('/x', $entry.PSChildName) (Join-Path $DataDirectory 'logs\msi-uninstall.log') }
else { Write-Host '[ATM360 lab] No MSI installation found. If you installed from a staged tree, run scripts\Uninstall-Atm360Agent.ps1 and delete the install folder.' }
if ($RemoveData -and (Test-Path -LiteralPath $DataDirectory)) { Remove-Item -LiteralPath $DataDirectory -Recurse -Force; Write-Host "[ATM360 lab] Removed $DataDirectory" }
else { Write-Host "[ATM360 lab] Kept $DataDirectory (use -RemoveData to delete logs, journal and settings)." }
