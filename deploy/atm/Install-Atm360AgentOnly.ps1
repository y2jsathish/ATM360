#Requires -Version 5.1
<#
.SYNOPSIS
    Installs or upgrades the ATM360 Agent-only package on a production ATM, silently, with configuration checks before anything changes and a health check
    (with automatic rollback) afterwards.

.DESCRIPTION
    Order, and why:
      1. Validate the MSI hash (its .sha256 file) and the site configuration (Test-AgentOnlyConfiguration). Nothing is changed if either fails.
      2. Remember the current version, its MSI and configuration (rollback\agent-only-state.json), so Rollback-Atm360AgentOnly.ps1 can go back.
      3. Install the MSI (msiexec /qn). The service is registered but not started.
      4. Write the site configuration, run "ATM360.Agent.exe --validate-config", set delayed start and recovery, start.
      5. Verify-Atm360AgentOnly.ps1 until it passes or the timeout ends. On failure the installer rolls back by itself.
    The MSI keeps the previous MSI in $DataDirectory\installers\<version> for the rollback. The site configuration holds no secrets: the client certificate is
    referred to by thumbprint and must already be in LocalMachine\My (this package never carries private keys).
    -DryRun prints the plan and changes nothing. Not run on a Windows machine by the environment that wrote it. Rehearse on a spare ATM first.

.EXAMPLE
    .\Install-Atm360AgentOnly.ps1 -MsiPath .\ATM360-agent-1.0.0-win-x86.msi -ConfigPath .\ATM0042.appsettings.json
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$MsiPath,
    [Parameter(Mandatory)][string]$ConfigPath,
    [string]$InstallPath = "${env:ProgramFiles(x86)}\ATM360\Agent",
    [string]$DataDirectory = "$env:ProgramData\ATM360",
    [int]$StartTimeoutSeconds = 90,
    [switch]$SkipRollbackOnFailure,
    [switch]$DryRun
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '_AgentOnlyCommon.ps1')
function Say([string]$t) { Write-Host "[ATM360 agent] $(if ($DryRun) { '[dry run] ' })$t" }

if (-not $DryRun) {
    if (-not ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'Run as administrator.' }
    if (-not (Test-Path -LiteralPath $MsiPath)) { throw "MSI not found: $MsiPath" }
    if (-not (Test-Path -LiteralPath $ConfigPath)) { throw "Configuration not found: $ConfigPath" }
}

# 1. integrity and configuration
$sumFile = "$MsiPath.sha256"
if (Test-Path -LiteralPath $sumFile) {
    $expect = ((Get-Content $sumFile -Raw).Trim() -split '\s+')[0]
    if ((Get-FileHash -LiteralPath $MsiPath -Algorithm SHA256).Hash.ToLower() -ne $expect) { throw 'The MSI does not match its .sha256 file. Do not install it.' }
    Say 'MSI hash matches its .sha256 file'
} else { Write-Warning 'No .sha256 file next to the MSI: its integrity was not checked.' }

$config = if (Test-Path -LiteralPath $ConfigPath) { Get-Content -LiteralPath $ConfigPath -Raw } else { '{}' }
if ((Write-Results (Test-AgentOnlyConfiguration -Json $config)) -gt 0) { throw 'The configuration is not acceptable. Nothing was changed.' }
$cfgObj = $config | ConvertFrom-Json
if (-not $DryRun -and $cfgObj.PSObject.Properties['Transport'] -and $cfgObj.Transport.Enabled -eq $true) {
    $thumb = ([string]$cfgObj.Transport.CertificateThumbprint).ToUpper()
    if (-not (Get-ChildItem Cert:\LocalMachine\My | Where-Object Thumbprint -eq $thumb)) { throw "Certificate $thumb is not in LocalMachine\My. Import it (with its private key) first; this package never carries private keys." }
}

if ($DryRun) {
    Say "previous version -> $DataDirectory\rollback\agent-only-state.json"
    Say "msiexec /i $MsiPath /qn /norestart /l*v $DataDirectory\logs\agent-msi-install.log"
    Say "write $DataDirectory\appsettings.Local.json from $ConfigPath"
    Say 'ATM360.Agent.exe --validate-config; sc config start=delayed-auto; recovery 1/5/15 min; start'
    Say 'Verify-Atm360AgentOnly.ps1 until it passes (timeout), automatic rollback on failure'
    return
}

# 2. remember what to roll back to
$logs = Join-Path $DataDirectory 'logs'; $state = Join-Path $DataDirectory 'rollback'
Set-DataDirectoryAcl $DataDirectory; New-Item -ItemType Directory -Force -Path $logs, $state, (Join-Path $DataDirectory 'installers') | Out-Null
$previous = Get-InstalledAgentOnlyVersion
$local = Join-Path $DataDirectory 'appsettings.Local.json'
$stamp = [DateTime]::UtcNow.ToString('yyyyMMddTHHmmssZ')
$stateFile = Join-Path $state 'agent-only-state.json'
if ($previous) {
    $cfgBackup = Join-Path $state "agent-only.appsettings.Local.$stamp.json"
    if (Test-Path $local) { Copy-Item $local $cfgBackup }
    $prevMsi = Get-ChildItem (Join-Path $DataDirectory "installers\$previous") -Filter *.msi -ErrorAction SilentlyContinue | Select-Object -First 1
    [ordered]@{ previousVersion = $previous; previousMsi = $(if ($prevMsi) { $prevMsi.FullName } else { $null }); configBackup = $(if (Test-Path $local) { $cfgBackup } else { $null }); utc = $stamp } |
        ConvertTo-Json | Set-Content $stateFile -Encoding utf8
    Say "currently installed: $previous (recorded for rollback)"
}
elseif (Test-Path $stateFile) { Remove-Item $stateFile }   # a first install has nothing to go back to

function Roll-Back([string]$why) {
    Write-Host "[ATM360 agent] $why" -ForegroundColor Red
    if ($SkipRollbackOnFailure) { Write-Host '[ATM360 agent] -SkipRollbackOnFailure: leaving the machine as it is. Run Rollback-Atm360AgentOnly.ps1 when ready.' -ForegroundColor Yellow; return }
    Write-Host '[ATM360 agent] Rolling back' -ForegroundColor Yellow
    & (Join-Path $PSScriptRoot 'Rollback-Atm360AgentOnly.ps1') -InstallPath $InstallPath -DataDirectory $DataDirectory -Automatic
}

# site configuration: written before the install so a failed MSI never leaves a new service with an old configuration. Atomic replace; the old file is backed up.
$tmp = "$local.tmp"; Set-Content -LiteralPath $tmp -Value $config -Encoding utf8; Move-Item -LiteralPath $tmp -Destination $local -Force
Say "wrote $local"

$exe = Join-Path $InstallPath 'ATM360.Agent.exe'
try {
    Say 'Installing the MSI (msiexec /qn)'
    Invoke-Msi @('/i', "`"$MsiPath`"") (Join-Path $logs "agent-msi-install-$stamp.log")
    $out = & $exe --validate-config "--Agent:DataDirectory=$DataDirectory" 2>&1
    if ($LASTEXITCODE -ne 0) { $out | ForEach-Object { Write-Host $_ }; throw "The agent rejects the configuration (exit $LASTEXITCODE)." }
    if (-not [Diagnostics.EventLog]::SourceExists('ATM360 Agent')) { New-EventLog -LogName Application -Source 'ATM360 Agent' }
    Set-AgentServiceConfiguration
    Start-Service -Name ATM360Agent
    $newVersion = Get-InstalledAgentOnlyVersion
    $dest = Join-Path $DataDirectory "installers\$newVersion"; New-Item -ItemType Directory -Force -Path $dest | Out-Null; Copy-Item -LiteralPath $MsiPath -Destination $dest -Force   # kept for a later rollback
    $deadline = (Get-Date).AddSeconds($StartTimeoutSeconds)
    do { Start-Sleep -Seconds 3; $res = & (Join-Path $PSScriptRoot 'Verify-Atm360AgentOnly.ps1') -InstallPath $InstallPath -DataDirectory $DataDirectory -Quiet -PassThru } while ((Get-Date) -lt $deadline -and @($res | Where-Object Status -eq 'FAIL').Count -gt 0)
    if ((Write-Results $res) -gt 0) { throw 'The health check failed.' }
}
catch { Roll-Back "Install failed: $($_.Exception.Message)"; throw }
Say "Done. Agent $(Get-InstalledAgentOnlyVersion) is installed and healthy. Log folder: $logs"
