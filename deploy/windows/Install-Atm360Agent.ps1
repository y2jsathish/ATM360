#Requires -Version 5.1
#Requires -RunAsAdministrator
<#
.SYNOPSIS
    Installs or upgrades the ATM360 Agent as a Windows Service.

.DESCRIPTION
    Idempotent: run it again to upgrade. It validates the configuration before touching the service, so a bad configuration never replaces a
    working installation. Steps:
      1. Check the package (ATM360.Agent.exe, appsettings.json).
      2. Create the data directory and restrict it to SYSTEM, Administrators and the service account.
      3. Create the Windows Event Log source (needs administrator rights, which the service account does not have).
      4. Run "ATM360.Agent.exe --validate-config" and stop if it reports problems.
      5. Stop an existing service, create or update it (delayed automatic start), set recovery actions, and start it.
      6. Wait for the service to report Running and for the heartbeat file to appear.

.PARAMETER PackagePath
    Folder that contains the published agent (ATM360.Agent.exe).

.PARAMETER InstallPath
    Where the agent is installed. Default: C:\Program Files (x86)\ATM360\Agent (a 32-bit process).

.PARAMETER DataDirectory
    Logs, journal and heartbeat. Default: C:\ProgramData\ATM360.

.PARAMETER Credential
    Account to run as. Default: LocalSystem. A dedicated account must have rights to use the XFS manager and the service providers; test that on the
    target image before using it in production.

.EXAMPLE
    .\Install-Atm360Agent.ps1 -PackagePath .\publish
#>
[CmdletBinding(SupportsShouldProcess = $true)]
param(
    [Parameter(Mandatory = $true)][string]$PackagePath,
    [string]$InstallPath = "${env:ProgramFiles(x86)}\ATM360\Agent",
    [string]$DataDirectory = "$env:ProgramData\ATM360",
    [System.Management.Automation.PSCredential]$Credential,
    [string]$ServiceName = 'ATM360Agent',
    [int]$StartTimeoutSeconds = 60
)

$ErrorActionPreference = 'Stop'
$EventSource = 'ATM360 Agent'
$exeName = 'ATM360.Agent.exe'

function Write-Step($text) { Write-Host "[ATM360] $text" }

# 1. package
$package = (Resolve-Path -LiteralPath $PackagePath).Path
if (-not (Test-Path -LiteralPath (Join-Path $package $exeName))) { throw "$exeName was not found in $package." }
if (-not (Test-Path -LiteralPath (Join-Path $package 'appsettings.json'))) { throw "appsettings.json was not found in $package." }

# 2. data directory and permissions
Write-Step "Preparing $DataDirectory"
New-Item -ItemType Directory -Force -Path $DataDirectory | Out-Null
$account = if ($Credential) { $Credential.UserName } else { 'NT AUTHORITY\SYSTEM' }
& icacls.exe $DataDirectory /inheritance:r /grant:r "NT AUTHORITY\SYSTEM:(OI)(CI)F" "BUILTIN\Administrators:(OI)(CI)F" "${account}:(OI)(CI)M" | Out-Null
if ($LASTEXITCODE -ne 0) { throw "Could not set permissions on $DataDirectory (icacls exit code $LASTEXITCODE)." }

# 3. event log source
if (-not [System.Diagnostics.EventLog]::SourceExists($EventSource)) {
    Write-Step "Creating event log source '$EventSource'"
    New-EventLog -LogName Application -Source $EventSource
}

# 4. validate the configuration that will be used. The staged copy is validated before anything on disk is replaced.
Write-Step 'Validating configuration'
$staged = Join-Path $env:TEMP ("atm360-validate-" + [guid]::NewGuid().ToString('N'))
Copy-Item -LiteralPath $package -Destination $staged -Recurse
try {
    $output = & (Join-Path $staged $exeName) --validate-config "--Agent:DataDirectory=$DataDirectory" 2>&1
    if ($LASTEXITCODE -ne 0) {
        $output | ForEach-Object { Write-Host $_ }
        throw "The configuration is not valid (exit code $LASTEXITCODE). The service was not changed."
    }
} finally {
    Remove-Item -LiteralPath $staged -Recurse -Force -ErrorAction SilentlyContinue
}

# 5. stop, copy, create or update, recovery, start
$existing = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
if ($existing -and $existing.Status -ne 'Stopped') {
    Write-Step 'Stopping the running service'
    Stop-Service -Name $ServiceName -Force
    $existing.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(60))
}

Write-Step "Copying files to $InstallPath"
New-Item -ItemType Directory -Force -Path $InstallPath | Out-Null
# appsettings.json is part of the package; site settings live in $DataDirectory\appsettings.Local.json and are never overwritten
Copy-Item -Path (Join-Path $package '*') -Destination $InstallPath -Recurse -Force

$binPath = '"' + (Join-Path $InstallPath $exeName) + '"'
if (-not $existing) {
    Write-Step "Creating service $ServiceName"
    $svcArgs = @{
        Name           = $ServiceName
        BinaryPathName = $binPath
        DisplayName    = 'ATM360 Agent'
        Description    = 'Monitors ATM hardware through CEN/XFS and records events for ATM360.'
        StartupType    = 'Automatic'
    }
    if ($Credential) { $svcArgs.Credential = $Credential }
    New-Service @svcArgs | Out-Null
} else {
    Write-Step "Updating service $ServiceName"
    & sc.exe config $ServiceName binPath= $binPath | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "sc.exe config failed ($LASTEXITCODE)." }
}

# Delayed automatic start: the XFS manager and the service providers start with the ATM application, and the agent should not race them.
& sc.exe config $ServiceName start= delayed-auto | Out-Null
if ($LASTEXITCODE -ne 0) { throw "sc.exe config start= failed ($LASTEXITCODE)." }

# Recovery: restart after 1 minute, then 5 minutes, then 15 minutes. The counter resets after one day without failure. These growing delays are
# the crash-loop protection: a process that keeps dying is not restarted in a tight loop against the XFS manager.
& sc.exe failure $ServiceName reset= 86400 actions= restart/60000/restart/300000/restart/900000 | Out-Null
if ($LASTEXITCODE -ne 0) { throw "sc.exe failure failed ($LASTEXITCODE)." }
# Also apply the recovery actions when the process exits with a non-zero code (for example 78, invalid configuration), not only when it crashes.
& sc.exe failureflag $ServiceName 1 | Out-Null

Write-Step 'Starting the service'
Start-Service -Name $ServiceName

# 6. verify
$deadline = (Get-Date).AddSeconds($StartTimeoutSeconds)
$heartbeat = Join-Path $DataDirectory 'heartbeat.json'
while ((Get-Date) -lt $deadline) {
    $svc = Get-Service -Name $ServiceName
    if ($svc.Status -eq 'Running' -and (Test-Path -LiteralPath $heartbeat)) {
        $state = (Get-Content -LiteralPath $heartbeat -Raw | ConvertFrom-Json)
        Write-Step "Running. Agent $($state.AgentId), version $($state.Version), health $($state.Health)."
        exit 0
    }
    Start-Sleep -Seconds 2
}
throw "The service did not reach Running with a heartbeat within $StartTimeoutSeconds seconds. See $DataDirectory\logs and the Application event log (source '$EventSource')."
