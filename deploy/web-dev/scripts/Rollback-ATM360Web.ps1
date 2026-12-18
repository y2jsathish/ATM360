#Requires -Version 5.1
<#
.SYNOPSIS
    Rolls the ATM360 Web portal back to the previous release, or removes the web service entirely (-Remove). Touches only ATM360-Web and C:\ATM360\web.
    Never touches ATM360-AgentSite, ATM360-UserSite, the database, certificates or ATMs. -DryRun changes nothing.
#>
[CmdletBinding(SupportsShouldProcess)]
param([string]$InstallRoot = 'C:\ATM360', [switch]$Remove, [switch]$DryRun)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '_WebCommon.ps1')
$webRoot = Join-Path $InstallRoot 'web'
$statePath = Join-Path $webRoot 'install-state.json'
$journal = Join-Path $webRoot 'logs\install.jsonl'
$svc = $script:WebService
if ($svc -in $script:ProtectedServices) { throw 'Refusing: the web service name collides with a protected service.' }
if (-not (Test-Path $statePath)) { throw "No $statePath. Nothing to roll back." }
$state = Read-Json $statePath
if (-not $DryRun) { Assert-Administrator }
function Do-Step([string]$Text, [scriptblock]$Body) { Step $Text -DryRun:$DryRun; if (-not $DryRun) { & $Body; Write-Journal $journal 'ok' $Text } }

if ($Remove) {
    Do-Step "stop and delete service $svc, remove the junction and the firewall rule (releases and logs are kept)" {
        if (Get-Service $svc -ErrorAction SilentlyContinue) { Stop-Service $svc -Force -ErrorAction SilentlyContinue; & sc.exe delete $svc | Out-Null }
        $cur = Join-Path $webRoot 'current'; if (Test-Path $cur) { cmd /c rmdir "`"$cur`"" | Out-Null }
        Get-NetFirewallRule -DisplayName 'ATM360 Web' -ErrorAction SilentlyContinue | Remove-NetFirewallRule
    }
    Step 'Removed. The existing ATM360 services and database were not touched.' -DryRun:$DryRun
    return
}

if (-not $state.previousRelease -or -not (Test-Path $state.previousRelease)) { throw 'There is no previous release to roll back to. Use -Remove to uninstall the web portal.' }
Do-Step "stop $svc, point current at $($state.previousRelease), start $svc" {
    $cur = Join-Path $webRoot 'current'
    Stop-Service $svc -Force; $null = (Get-Service $svc).WaitForStatus('Stopped', '00:00:30')
    cmd /c rmdir "`"$cur`"" | Out-Null
    New-Item -ItemType Junction -Path $cur -Target $state.previousRelease | Out-Null
    Start-Service $svc
}
Do-Step 'record rollback' {
    $state | Add-Member -NotePropertyName rolledBackUtc -NotePropertyValue ([DateTime]::UtcNow.ToString('o')) -Force
    $state | Add-Member -NotePropertyName release -NotePropertyValue $state.previousRelease -Force
    $state | Add-Member -NotePropertyName previousRelease -NotePropertyValue $null -Force
    $state | ConvertTo-Json | Set-Content -LiteralPath $statePath -Encoding UTF8
}
Step 'Rolled back. Run Verify-ATM360Web.ps1.' -DryRun:$DryRun
