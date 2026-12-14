#Requires -Version 5.1
<#
.SYNOPSIS
    Installs or upgrades the ATM360 lab package on an ATM lab machine, silently, with certificate and read-only checks before anything changes and a
    health check (with automatic rollback) afterwards.

.DESCRIPTION
    Order, and why:
      1. Validate input and the client certificate in LocalMachine\My (in date, private key, client-auth, CN = TerminalId, chains). Nothing is changed if it fails.
      2. Render the site configuration and check it against the lab restrictions (no remote operations, no self-healing, HTTPS and certificate, no secrets).
      3. Remember the current version, its MSI and configuration, so Rollback-Atm360Lab.ps1 can go back.
      4. Install: the MSI (msiexec /qn) or, without an MSI, -PackageFolder (the staged tree) through the existing deploy\windows\Install-Atm360Agent.ps1.
      5. Write configuration, run "ATM360.Agent.exe --validate-config", set delayed start and recovery, start.
      6. Verify-Atm360Lab.ps1. On failure the installer rolls back by itself.
    The lab package is read-only toward the ATM: the agent only reads device status, the Explorer's native layer refuses every write operation, and remote
    operations stay off. This script refuses to produce a configuration that says otherwise.
    -DryRun prints the plan and changes nothing. Not run on a Windows machine by the environment that wrote it.

.EXAMPLE
    .\Install-Atm360Lab.ps1 -MsiPath .\ATM360-lab-1.0.0-win-x86.msi -TerminalId LAB0001 -Vendor NCR -ServerUrl https://atm360-lab.example.bank/ -CertificateThumbprint 0123...ABCD
.EXAMPLE
    .\Install-Atm360Lab.ps1 -MsiPath .\lab.msi -TerminalId LAB0002 -Vendor DN -OfflineLab      # no server: capture and certify locally only
#>
[CmdletBinding()]
param(
    [string]$MsiPath,
    [string]$PackageFolder,
    [Parameter(Mandatory)][string]$TerminalId,
    [Parameter(Mandatory)][ValidateSet('DN', 'DieboldNixdorf', 'NCR', 'Hyosung', 'GRG', 'OKI')][string]$Vendor,
    [string]$ServerUrl,
    [string]$CertificateThumbprint,
    [switch]$OfflineLab,
    [string]$InstallPath = "${env:ProgramFiles(x86)}\ATM360\Lab",
    [string]$DataDirectory = "$env:ProgramData\ATM360",
    [int]$StartTimeoutSeconds = 90,
    [switch]$SkipRollbackOnFailure,
    [switch]$DryRun
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '_AtmCommon.ps1')

if (-not $MsiPath -and -not $PackageFolder) { throw 'Give -MsiPath (the MSI) or -PackageFolder (the staged tree).' }
if ($MsiPath -and $PackageFolder) { throw 'Give -MsiPath or -PackageFolder, not both.' }
if ($OfflineLab -and ($ServerUrl -or $CertificateThumbprint)) { throw '-OfflineLab means no server connection; do not also pass -ServerUrl or -CertificateThumbprint.' }
if (-not $OfflineLab -and (-not $ServerUrl -or -not $CertificateThumbprint)) { throw 'Online lab machines need -ServerUrl and -CertificateThumbprint (certificate authentication). Use -OfflineLab for none.' }
if (-not $DryRun) {
    if (-not ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'Run as administrator.' }
}

$version = $null
if ($MsiPath) {
    if (-not $DryRun -and -not (Test-Path -LiteralPath $MsiPath)) { throw "MSI not found: $MsiPath" }
    $sumFile = "$MsiPath.sha256"
    if (Test-Path -LiteralPath $sumFile) {
        $expect = ((Get-Content $sumFile -Raw).Trim() -split '\s+')[0]
        if ((Get-FileHash -LiteralPath $MsiPath -Algorithm SHA256).Hash.ToLower() -ne $expect) { throw 'The MSI does not match its .sha256 file. Do not install it.' }
        Step 'MSI hash matches its .sha256 file' -DryRun:$DryRun
    } else { Write-Warning 'No .sha256 file next to the MSI: its integrity was not checked.' }
}

# 1. certificate
if (-not $OfflineLab) {
    $thumb = ($CertificateThumbprint -replace '\s', '').ToUpper()
    if ($DryRun) { Step "check certificate $thumb in LocalMachine\My (in date, private key, client auth, CN=$TerminalId, chain)" -DryRun }
    else {
        $cert = Get-ChildItem Cert:\LocalMachine\My | Where-Object Thumbprint -eq $thumb | Select-Object -First 1
        if (-not $cert) { throw "Certificate $thumb is not in LocalMachine\My. Import it (with its private key) first; this package never carries private keys." }
        $res = Test-LabCertificate -Certificate $cert -TerminalId $TerminalId
        if ((Write-Results $res) -gt 0) { throw 'The client certificate is not acceptable. Nothing was changed.' }
    }
}

# 2. configuration and lab restrictions
$config = New-LabConfiguration -TerminalId $TerminalId -Vendor $Vendor -ServerUrl $ServerUrl -CertificateThumbprint $thumb -DataDirectory $DataDirectory
$bad = Write-Results (Test-LabConfiguration -Json $config)
if ($bad -gt 0) { throw 'The configuration breaks a lab restriction. Nothing was changed.' }
if ($DryRun) {
    Step "previous version -> $DataDirectory\rollback\state.json" -DryRun
    Step $(if ($MsiPath) { "msiexec /i $MsiPath /qn /norestart /l*v $DataDirectory\logs\msi-install.log" } else { "Install-Atm360Agent.ps1 -PackagePath $PackageFolder\agent, then copy explorer, certification, scripts, vendor-lab to $InstallPath" }) -DryRun
    Step "write $DataDirectory\appsettings.Local.json (TerminalId $TerminalId, vendor $(ConvertTo-AgentVendor $Vendor), $(if ($OfflineLab) { 'offline' } else { $ServerUrl }))" -DryRun
    Step 'ATM360.Agent.exe --validate-config; sc config start=delayed-auto; recovery 1/5/15 min; start' -DryRun
    Step 'Verify-Atm360Lab.ps1; automatic rollback on failure' -DryRun
    return
}

# 3. remember what to roll back to
$logs = Join-Path $DataDirectory 'logs'; $state = Join-Path $DataDirectory 'rollback'
Set-DataDirectoryAcl $DataDirectory; New-Item -ItemType Directory -Force -Path $logs, $state, (Join-Path $DataDirectory 'installers') | Out-Null
$previous = Get-InstalledLabVersion
$local = Join-Path $DataDirectory 'appsettings.Local.json'
$stamp = [DateTime]::UtcNow.ToString('yyyyMMddTHHmmssZ')
$stateFile = Join-Path $state 'state.json'
if ($previous -or (Test-Path -LiteralPath $InstallPath)) {
    $cfgBackup = Join-Path $state "appsettings.Local.$stamp.json"
    if (Test-Path $local) { Copy-Item $local $cfgBackup }
    $filesBackup = $null
    if ($PackageFolder -and (Test-Path -LiteralPath $InstallPath)) { $filesBackup = Join-Path $state "files-$stamp"; Copy-Item -LiteralPath $InstallPath -Destination $filesBackup -Recurse }
    $prevMsi = if ($previous) { Get-ChildItem (Join-Path $DataDirectory "installers\$previous") -Filter *.msi -ErrorAction SilentlyContinue | Select-Object -First 1 }
    [ordered]@{ previousVersion = $previous; previousMsi = $(if ($prevMsi) { $prevMsi.FullName } else { $null }); configBackup = $(if (Test-Path $local) { $cfgBackup } else { $null })
                filesBackup = $filesBackup; utc = $stamp } | ConvertTo-Json | Set-Content $stateFile -Encoding utf8
    Step "currently installed: $previous (recorded for rollback)"
}
elseif (Test-Path $stateFile) { Remove-Item $stateFile }   # a first install has nothing to go back to

function Roll-Back([string]$why) {
    Write-Host "[ATM360 lab] $why" -ForegroundColor Red
    if ($SkipRollbackOnFailure) { Write-Host '[ATM360 lab] -SkipRollbackOnFailure: leaving the machine as it is. Run Rollback-Atm360Lab.ps1 when ready.' -ForegroundColor Yellow; return }
    Write-Host '[ATM360 lab] Rolling back' -ForegroundColor Yellow
    & (Join-Path $PSScriptRoot 'Rollback-Atm360Lab.ps1') -InstallPath $InstallPath -DataDirectory $DataDirectory -Automatic
}

# site configuration: written before the install so both paths validate it. Atomic replace; the previous file is already backed up.
$tmp = "$local.tmp"; Set-Content -LiteralPath $tmp -Value $config -Encoding utf8; Move-Item -LiteralPath $tmp -Destination $local -Force
Step "wrote $local"

$exe = Join-Path $InstallPath 'Agent\ATM360.Agent.exe'
try {
    # 4. files and the service
    if ($MsiPath) {
        Step 'Installing the MSI (msiexec /qn)'
        $null = Invoke-Msi @('/i', $MsiPath) (Join-Path $logs "msi-install-$stamp.log")
        $out = & $exe --validate-config "--Agent:DataDirectory=$DataDirectory" 2>&1
        if ($LASTEXITCODE -ne 0) { $out | ForEach-Object { Write-Host $_ }; throw "The agent rejects the configuration (exit $LASTEXITCODE)." }
        if (-not [Diagnostics.EventLog]::SourceExists('ATM360 Agent')) { New-EventLog -LogName Application -Source 'ATM360 Agent' }
        Set-AgentServiceConfiguration
        Start-Service -Name ATM360Agent
        $newVersion = Get-InstalledLabVersion
        $dest = Join-Path $DataDirectory "installers\$newVersion"; New-Item -ItemType Directory -Force -Path $dest | Out-Null; Copy-Item -LiteralPath $MsiPath -Destination $dest -Force   # kept for a later rollback
    }
    else {
        Step 'Installing from the staged tree (existing Install-Atm360Agent.ps1 for the service)'
        $pf = (Resolve-Path -LiteralPath $PackageFolder).Path
        & (Join-Path $pf 'scripts\Install-Atm360Agent.ps1') -PackagePath (Join-Path $pf 'agent') -InstallPath (Join-Path $InstallPath 'Agent') -DataDirectory $DataDirectory -StartTimeoutSeconds $StartTimeoutSeconds
        foreach ($d in 'explorer:XfsExplorer', 'certification:VendorCertification', 'scripts:scripts', 'root:.') {
            $src, $dst = $d -split ':'; Copy-Item -Path (Join-Path $pf "$src\*") -Destination (Join-Path $InstallPath $dst) -Recurse -Force
        }
        Set-AgentServiceConfiguration
    }
    # 6. health
    $deadline = (Get-Date).AddSeconds($StartTimeoutSeconds)
    do { Start-Sleep -Seconds 3; $res = & (Join-Path $PSScriptRoot 'Verify-Atm360Lab.ps1') -InstallPath $InstallPath -DataDirectory $DataDirectory -Quiet -PassThru } while ((Get-Date) -lt $deadline -and @($res | Where-Object Status -eq 'FAIL').Count -gt 0)
    if ((Write-Results $res) -gt 0) { throw 'The health check failed.' }
}
catch { Roll-Back "Install failed: $($_.Exception.Message)"; throw }
Step "Done. $TerminalId ($Vendor) is installed, read-only, and healthy. Log folder: $logs"
