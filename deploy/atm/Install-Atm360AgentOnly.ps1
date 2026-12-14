#Requires -Version 5.1
<#
.SYNOPSIS
    Installs or upgrades the ATM360 Agent-only package on a production ATM, silently, with configuration checks before anything changes and a health check
    (with automatic rollback) afterwards.

.DESCRIPTION
    Order, and why. Every failure says which stage it happened in: PREFLIGHT (nothing changed), MSI, CONFIG, SERVICE or HEALTH.
      1. PREFLIGHT. Resolve both paths to absolute paths; check the MSI exists, is readable, is a valid ATM360 Agent package and matches its .sha256 file; check the site
         configuration with the Agent's OWN validator (ATM360.Agent.exe --validate-config, run from the MSI's extracted files, no hardware touched) plus the production policy rules.
         If anything fails, nothing is installed and nothing is rolled back.
      2. Remember the current version, its MSI and configuration (rollback\agent-only-state.json), so Rollback-Atm360AgentOnly.ps1 can go back.
      3. MSI. Install it (msiexec /qn). The service is registered but not started. The site file is written only AFTER this succeeds.
      4. CONFIG. Write the site configuration, run "ATM360.Agent.exe --validate-config" on the installed Agent, set delayed start and recovery.
      5. SERVICE. Start it.
      6. HEALTH. Verify level 1 (installation health) until it passes or the timeout ends. Level 2 (hardware monitoring) is reported but does not decide the install:
         an ATM whose XFS devices are not yet reachable still has a correctly installed Agent.
      After a failure in stage 3 to 6 the installer rolls back by itself (unless -SkipRollbackOnFailure).
    The MSI keeps the previous MSI in $DataDirectory\installers\<version> for the rollback. The site configuration holds no secrets: the client certificate is
    referred to by thumbprint and must already be in LocalMachine\My (this package never carries private keys).
    -DryRun prints the plan and changes nothing. Not run on a Windows machine by the environment that wrote it. Rehearse on a spare ATM first.

.NOTES
    -RehearseFailureAt makes the installer fail on purpose at a stage (AfterMsiInstall, ServiceStart or HealthCheck) so the rollback can be rehearsed on a spare ATM. It does nothing else.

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
    [ValidateSet('None', 'AfterMsiInstall', 'ServiceStart', 'HealthCheck')][string]$RehearseFailureAt = 'None',
    [switch]$DryRun
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '_AgentOnlyCommon.ps1')
function Say([string]$t) { Write-Host "[ATM360 agent] $(if ($DryRun) { '[dry run] ' })$t" }
# A failure that names its stage. The stage decides whether anything has to be undone.
function Fail([string]$Stage, [string]$Message, [System.Exception]$Inner) {
    $e = New-Object System.Exception "[$Stage] $Message", $Inner
    $e.Data['Stage'] = $Stage
    throw $e
}

# ---- 1. PREFLIGHT: paths, package, configuration. Nothing is changed here. ----
try {
    $MsiPath = Resolve-AbsolutePath $MsiPath
    $ConfigPath = Resolve-AbsolutePath $ConfigPath
    $InstallPath = Resolve-AbsolutePath $InstallPath
    $DataDirectory = Resolve-AbsolutePath $DataDirectory
}
catch { Fail 'PREFLIGHT' "A path is not usable: $($_.Exception.Message)" $_.Exception }
Say "MSI: $MsiPath"; Say "Configuration: $ConfigPath"

if (-not $DryRun) {
    if (-not ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { Fail 'PREFLIGHT' 'Run as administrator.' }
    if (-not (Test-Path -LiteralPath $ConfigPath -PathType Leaf)) { Fail 'PREFLIGHT' "Configuration not found: $ConfigPath" }
    $pkg = Test-MsiPackage -Path $MsiPath
    if (-not $pkg.Ok) { Fail 'PREFLIGHT' $pkg.Reason }
    $current = Get-InstalledAgentOnlyVersion
    if ($current -and $pkg.ProductVersion -and ([version]$pkg.ProductVersion) -lt ([version]$current)) { Fail 'PREFLIGHT' "This package is version $($pkg.ProductVersion) and a newer version ($current) is installed. Downgrades are refused. Use Rollback-Atm360AgentOnly.ps1 to go back to the recorded previous version, or uninstall first." }
    Say "package: $($pkg.ProductName) $($pkg.ProductVersion) ($(if ($pkg.DatabaseChecked) { 'opened as a Windows Installer database' } else { 'header checked only: Windows Installer COM is not available' }))"
}

$sumFile = "$MsiPath.sha256"
if (Test-Path -LiteralPath $sumFile) {
    $expect = ((Get-Content -LiteralPath $sumFile -Raw).Trim() -split '\s+')[0]
    if (-not (Test-Path -LiteralPath $MsiPath)) { if (-not $DryRun) { Fail 'PREFLIGHT' "MSI not found: $MsiPath" } }
    elseif ((Get-FileHash -LiteralPath $MsiPath -Algorithm SHA256).Hash.ToLower() -ne $expect.ToLower()) { Fail 'PREFLIGHT' 'The MSI does not match its .sha256 file. Do not install it.' }
    else { Say 'MSI hash matches its .sha256 file' }
}
else { Write-Warning 'No .sha256 file next to the MSI: its integrity was not checked.' }

$config = if (Test-Path -LiteralPath $ConfigPath) { Get-Content -LiteralPath $ConfigPath -Raw } else { '{}' }
$stamp = [DateTime]::UtcNow.ToString('yyyyMMddTHHmmssZ')
if ($DryRun) { $pre = Test-AgentOnlyConfiguration -Json $config }   # the Agent cannot be extracted from an MSI that may not exist yet: the schema mirror is the dry run's check
else { $pre = Test-AgentOnlyPreflight -ConfigPath $ConfigPath -MsiPath $MsiPath -ScratchRoot (Join-Path ([IO.Path]::GetTempPath()) "atm360-preflight-$stamp") }
if ((Write-Results $pre) -gt 0) { Fail 'PREFLIGHT' 'The configuration is not acceptable. Nothing was changed.' }
$cfgObj = $config | ConvertFrom-Json
if (-not $DryRun -and $cfgObj.PSObject.Properties['Transport'] -and $cfgObj.Transport.PSObject.Properties['Enabled'] -and $cfgObj.Transport.Enabled -eq $true) {
    $thumb = ([string]$cfgObj.Transport.CertificateThumbprint).ToUpper()
    if (-not (Get-ChildItem Cert:\LocalMachine\My | Where-Object Thumbprint -eq $thumb)) { Fail 'PREFLIGHT' "Certificate $thumb is not in LocalMachine\My. Import it (with its private key) first; this package never carries private keys." }
}

if ($DryRun) {
    Say "previous version -> $DataDirectory\rollback\agent-only-state.json"
    Say "msiexec /i $MsiPath /qn /norestart /l*v $DataDirectory\logs\agent-msi-install.log"
    Say "write $DataDirectory\appsettings.Local.json from $ConfigPath (after the MSI succeeded)"
    Say 'ATM360.Agent.exe --validate-config; sc config start=delayed-auto; recovery 1/5/15 min; start'
    Say 'Verify-Atm360AgentOnly.ps1 until level 1 passes (timeout), automatic rollback on failure'
    return
}

# ---- 2. remember what to roll back to ----
$logs = Join-Path $DataDirectory 'logs'; $state = Join-Path $DataDirectory 'rollback'
Set-DataDirectoryAcl $DataDirectory; New-Item -ItemType Directory -Force -Path $logs, $state, (Join-Path $DataDirectory 'installers') | Out-Null
$previous = Get-InstalledAgentOnlyVersion
$local = Join-Path $DataDirectory 'appsettings.Local.json'
$stateFile = Join-Path $state 'agent-only-state.json'
$cfgBackup = $null
if ($previous) {
    if (Test-Path -LiteralPath $local) { $cfgBackup = Join-Path $state "agent-only.appsettings.Local.$stamp.json"; Copy-Item -LiteralPath $local -Destination $cfgBackup }
    $prevMsi = Get-ChildItem (Join-Path $DataDirectory "installers\$previous") -Filter *.msi -ErrorAction SilentlyContinue | Select-Object -First 1
    [ordered]@{ previousVersion = $previous; previousMsi = $(if ($prevMsi) { $prevMsi.FullName } else { $null }); configBackup = $cfgBackup; utc = $stamp } |
        ConvertTo-Json | Set-Content -LiteralPath $stateFile -Encoding UTF8
    Say "currently installed: $previous (recorded for rollback)"
}
elseif (Test-Path -LiteralPath $stateFile) { Remove-Item -LiteralPath $stateFile }   # a first install has nothing to go back to

function Roll-Back([string]$why) {
    Write-Host "[ATM360 agent] $why" -ForegroundColor Red
    if ($SkipRollbackOnFailure) { Write-Host '[ATM360 agent] -SkipRollbackOnFailure: leaving the machine as it is. Run Rollback-Atm360AgentOnly.ps1 when ready.' -ForegroundColor Yellow; return }
    Write-Host '[ATM360 agent] Rolling back' -ForegroundColor Yellow
    & (Join-Path $PSScriptRoot 'Rollback-Atm360AgentOnly.ps1') -InstallPath $InstallPath -DataDirectory $DataDirectory -Automatic -FailedConfigStamp $stamp
}

$exe = Join-Path $InstallPath 'ATM360.Agent.exe'
$stage = 'MSI'
try {
    # ---- 3. MSI ----
    Say 'Installing the MSI (msiexec /qn)'
    $null = Invoke-Msi @('/i', $MsiPath) (Join-Path $logs "agent-msi-install-$stamp.log")
    $newVersion = Get-InstalledAgentOnlyVersion
    $dest = Join-Path $DataDirectory "installers\$newVersion"; New-Item -ItemType Directory -Force -Path $dest | Out-Null; Copy-Item -LiteralPath $MsiPath -Destination $dest -Force   # kept for a later rollback
    if ($RehearseFailureAt -eq 'AfterMsiInstall') { throw 'Rehearsed failure after the MSI install.' }

    # ---- 4. CONFIG: the site file goes in only now; atomic replace (the previous file was backed up above) ----
    $stage = 'CONFIG'
    $tmp = "$local.tmp"; Set-Content -LiteralPath $tmp -Value $config -Encoding UTF8; Move-Item -LiteralPath $tmp -Destination $local -Force
    Say "wrote $local"
    $out = & $exe --validate-config "--Agent:DataDirectory=$DataDirectory" 2>&1
    if ($LASTEXITCODE -ne 0) { $out | ForEach-Object { Write-Host $_ }; throw "The installed agent rejects the configuration (exit $LASTEXITCODE)." }
    if (-not [Diagnostics.EventLog]::SourceExists('ATM360 Agent')) { New-EventLog -LogName Application -Source 'ATM360 Agent' }
    Set-AgentServiceConfiguration

    # ---- 5. SERVICE ----
    $stage = 'SERVICE'
    if ($RehearseFailureAt -eq 'ServiceStart') { throw 'Rehearsed failure at service start.' }
    Start-Service -Name ATM360Agent

    # ---- 6. HEALTH: level 1 decides; level 2 is reported ----
    $stage = 'HEALTH'
    if ($RehearseFailureAt -eq 'HealthCheck') { throw 'Rehearsed failure at the health check.' }
    $deadline = (Get-Date).AddSeconds($StartTimeoutSeconds)
    do { Start-Sleep -Seconds 3; $res = @(& (Join-Path $PSScriptRoot 'Verify-Atm360AgentOnly.ps1') -InstallPath $InstallPath -DataDirectory $DataDirectory -Quiet -PassThru) } while ((Get-Date) -lt $deadline -and @($res | Where-Object { $_.Level -eq 1 -and $_.Status -eq 'FAIL' }).Count -gt 0)
    $fails = Write-Results $res
    if (@($res | Where-Object { $_.Level -eq 1 -and $_.Status -eq 'FAIL' }).Count -gt 0) { throw 'Installation health (level 1) failed.' }
    if ($fails -gt 0) { Write-Warning 'Level 1 (installation health) passed. Level 2 (hardware monitoring) has failing checks: the Agent is installed and running, but it is not yet monitoring the devices. See the lines above.' }
}
catch {
    $msg = "[$stage] Install failed: $($_.Exception.Message)"
    try { Roll-Back $msg } catch { $msg += " | ROLLBACK FAILED: $($_.Exception.Message)" }
    $e = New-Object System.Exception $msg, $_.Exception
    $e.Data['Stage'] = $stage
    throw $e
}
Say "Done. Agent $(Get-InstalledAgentOnlyVersion) is installed. Installation health (level 1) passed. Hardware monitoring (level 2) is reported above and must be confirmed against the real XFS devices. Log folder: $logs"
