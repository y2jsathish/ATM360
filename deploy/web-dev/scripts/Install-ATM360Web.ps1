#Requires -Version 5.1
<#
.SYNOPSIS
    Installs the ATM360 Web portal (DEV) on one Windows Server as the Windows service ATM360-Web (Kestrel, HTTPS, default port 5003). Idempotent; -DryRun changes nothing.

.DESCRIPTION
    Steps (each journalled to <InstallRoot>\web\logs\install.jsonl):
      1 preflight: Windows, administrator, ASP.NET Core 10 runtime, web port free and not 5001/5002, parameters valid, package files present, certificate present
      2 release: immutable folder <InstallRoot>\web\releases\<version>-<utc>, rendered appsettings.Production.json (and appsettings.Development.json for DevToken mode)
      3 service: ATM360-Web as NT SERVICE\ATM360-Web, read access to the server certificate private key, DEV token (DevToken mode only) into the service's private environment
      4 switch: junction <InstallRoot>\web\current -> the new release; previous release recorded for rollback
      5 start and wait for https://localhost:<port>/healthz
      6 writes <InstallRoot>\web\install-state.json (read by Rollback-ATM360Web.ps1)

    It does NOT touch: ATM360-AgentSite or ATM360-UserSite (ports 5001/5002), the ATM360 database, SQL Server, the existing certificates (it only reads the store and
    grants read access on one private key), or any ATM. The web portal has no database access at all.

    NOT EXECUTED on Windows by the environment that wrote it (a Linux cloud container): the Windows-only steps are unverified. Run -DryRun first, then on a throw-away VM.

.PARAMETER ParametersFile  JSON like configuration\web-dev.parameters.example.json (no secrets).
.PARAMETER DevTokenFile    AuthMode DevToken only: a file holding a DEV bearer token minted for the DEV signing key. Copied into the service's private environment as ATM360_TOKEN, never into
                           configuration. DEV tokens expire; re-run with a new file to refresh (the previous release is not changed).
.PARAMETER EntraSecretEnv  AuthMode Entra only: name of the environment variable holding the client secret on this machine (default ATM360_WEB_ENTRA_SECRET).
.EXAMPLE
    .\Install-ATM360Web.ps1 -ParametersFile ..\configuration\web-dev.parameters.json -DevTokenFile C:\ATM360\certs\dev-token.txt -DryRun
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$ParametersFile,
    [string]$PackagePath,
    [string]$InstallRoot = 'C:\ATM360',
    [string]$DevTokenFile,
    [string]$EntraSecretEnv = 'ATM360_WEB_ENTRA_SECRET',
    [switch]$OpenFirewall,
    [int]$KeepReleases = 3,
    [switch]$DryRun
)
$ErrorActionPreference = 'Stop'
if (-not $PackagePath) { $PackagePath = Split-Path $PSScriptRoot -Parent }
. (Join-Path $PSScriptRoot '_WebCommon.ps1')

$webRoot = Join-Path $InstallRoot 'web'
$journal = Join-Path $webRoot 'logs\install.jsonl'
$par = Read-Json $ParametersFile
$version = (Get-Content -LiteralPath (Join-Path $PackagePath 'VERSION') -Raw).Trim()
$port = [int]$par.WebPort
$authMode = [string]$par.AuthMode
$svc = $script:WebService
function Do-Step([string]$Text, [scriptblock]$Body) { Step $Text -DryRun:$DryRun; if (-not $DryRun) { & $Body; Write-Journal $journal 'ok' $Text } }

# ---- 1 preflight (read-only) ------------------------------------------------------------------------------------------------------------------
Step 'preflight' -DryRun:$DryRun
if ($PSVersionTable.PSVersion.Major -ge 6 -and -not $IsWindows) { if (-not $DryRun) { throw 'This installer needs Windows. Use -DryRun elsewhere.' } }
if (-not $DryRun) { Assert-Administrator }
if ($port -in $script:ProtectedPorts) { throw "WebPort $port belongs to the existing ATM360 server (5001 agent, 5002 user API). Choose another port." }
if ($authMode -notin @('DevToken', 'Entra')) { throw "AuthMode must be DevToken or Entra, not '$authMode'." }
if ($authMode -eq 'DevToken' -and -not $DevTokenFile -and -not $DryRun) { throw 'AuthMode DevToken needs -DevTokenFile.' }
if ($authMode -eq 'Entra' -and (-not $par.EntraAuthority -or -not $par.EntraClientId -or -not $par.EntraApiScope)) { throw 'AuthMode Entra needs EntraAuthority, EntraClientId and EntraApiScope.' }
if ($par.ApiBaseUrl -notmatch '^https://') { throw 'ApiBaseUrl must be https.' }
foreach ($f in 'app\ATM360.Web.dll', 'VERSION', 'configuration\appsettings.Web.dev.template.json') { if (-not (Test-Path (Join-Path $PackagePath $f))) { throw "Package file missing: $f" } }
if (-not $DryRun) {
    $dotnet = Get-ChildItem 'C:\Program Files\dotnet\shared\Microsoft.AspNetCore.App' -Directory -ErrorAction SilentlyContinue | Where-Object { $_.Name -like '10.*' }
    if (-not $dotnet) { throw 'ASP.NET Core 10 runtime (Hosting Bundle or runtime) is not installed.' }
    $existing = Get-Service $svc -ErrorAction SilentlyContinue
    if (-not $existing -and -not (Test-PortFree $port)) { throw "Port $port is already in use. Pick a free port in the parameters file; the installer will not stop whatever uses it." }
    $cert = Get-ChildItem Cert:\LocalMachine\My | Where-Object { $_.Subject -like "*$($par.ServerCertSubject)*" -and $_.NotAfter -gt (Get-Date) -and $_.HasPrivateKey } | Select-Object -First 1
    if (-not $cert) { throw "No valid certificate with a private key for subject '$($par.ServerCertSubject)' in LocalMachine\My. Re-use the DEV server certificate; this installer does not create or import certificates." }
}

# ---- 2 release --------------------------------------------------------------------------------------------------------------------------------
$release = Join-Path $webRoot ("releases\{0}-{1}" -f $version, [DateTime]::UtcNow.ToString('yyyyMMddHHmmss'))
$current = Join-Path $webRoot 'current'
$previous = $null
if (-not $DryRun -and (Test-Path $current)) { $previous = (Get-Item $current).Target; if ($previous -is [array]) { $previous = $previous[0] } }
Do-Step "release folder $release" {
    New-Item -ItemType Directory -Force -Path $release | Out-Null
    Copy-Item -Path (Join-Path $PackagePath 'app\*') -Destination $release -Recurse -Force
    $json = Expand-Template (Join-Path $PackagePath 'configuration\appsettings.Web.dev.template.json') $par
    Set-Content -LiteralPath (Join-Path $release 'appsettings.Production.json') -Value $json -Encoding UTF8
    if ($authMode -eq 'DevToken') { Set-Content -LiteralPath (Join-Path $release 'appsettings.Development.json') -Value $json -Encoding UTF8 }
    New-Item -ItemType Directory -Force -Path ([string]$par.LogRoot) | Out-Null
}

# ---- 3 service --------------------------------------------------------------------------------------------------------------------------------
$exe = Join-Path $current 'ATM360.Web.exe'
Do-Step "Windows service $svc (NT SERVICE\$svc, delayed automatic start)" {
    if (-not (Get-Service $svc -ErrorAction SilentlyContinue)) { New-Service -Name $svc -BinaryPathName "`"$exe`"" -DisplayName 'ATM360 Web portal' -Description 'ATM360 Web monitoring portal (DEV)' -StartupType Automatic | Out-Null }
    $o = & sc.exe config $svc binPath= "`"$exe`"" obj= "NT SERVICE\$svc" start= delayed-auto; if ($LASTEXITCODE) { throw "sc.exe config failed ($LASTEXITCODE): $o" }
    & sc.exe failure $svc reset= 86400 actions= restart/5000/restart/30000/restart/60000 | Out-Null
    # The service account may read the log folder and the one private key it needs for Kestrel. Nothing else is granted.
    & icacls ([string]$par.LogRoot) /grant "NT SERVICE\${svc}:(OI)(CI)M" | Out-Null
    $key = [System.Security.Cryptography.X509Certificates.RSACertificateExtensions]::GetRSAPrivateKey($cert)
    $keyFile = Join-Path $env:ProgramData ("Microsoft\Crypto\RSA\MachineKeys\" + $key.Key.UniqueName)
    if (Test-Path $keyFile) { & icacls $keyFile /grant "NT SERVICE\${svc}:R" | Out-Null }
    $envList = @('ASPNETCORE_ENVIRONMENT=' + $(if ($authMode -eq 'DevToken') { 'Development' } else { 'Production' }))
    if ($authMode -eq 'DevToken') {
        $tok = (Get-Content -LiteralPath $DevTokenFile -Raw).Trim()
        if ($tok.Split('.').Count -ne 3) { throw 'The DEV token file does not hold a JWT.' }
        $envList += "ATM360_TOKEN=$tok"
    }
    else {
        $secret = [Environment]::GetEnvironmentVariable($EntraSecretEnv, 'Machine')
        if ($secret) { $envList += "Portal__Auth__Entra__ClientSecret=$secret" }
    }
    Set-ItemProperty -Path "HKLM:\SYSTEM\CurrentControlSet\Services\$svc" -Name Environment -Value $envList -Type MultiString
    if ($OpenFirewall) { if (-not (Get-NetFirewallRule -DisplayName 'ATM360 Web' -ErrorAction SilentlyContinue)) { New-NetFirewallRule -DisplayName 'ATM360 Web' -Direction Inbound -Protocol TCP -LocalPort $port -Action Allow | Out-Null } }
}

# ---- 4 switch ---------------------------------------------------------------------------------------------------------------------------------
Do-Step "switch junction $current -> $release" {
    if (Get-Service $svc -ErrorAction SilentlyContinue | Where-Object Status -eq 'Running') { Stop-Service $svc -Force; $null = (Get-Service $svc).WaitForStatus('Stopped', '00:00:30') }
    if (Test-Path $current) { cmd /c rmdir "`"$current`"" | Out-Null }
    New-Item -ItemType Junction -Path $current -Target $release | Out-Null
}

# ---- 5 start and wait -------------------------------------------------------------------------------------------------------------------------
Do-Step "start $svc and wait for https://localhost:$port/healthz" {
    Start-Service $svc
    $ok = $false
    for ($i = 0; $i -lt 30 -and -not $ok; $i++) {
        Start-Sleep -Seconds 2
        try {
            # Certificate validation stays on: the request goes to the host name on the certificate, not to localhost.
            $r = Invoke-WebRequest -UseBasicParsing -Uri ("https://{0}:{1}/healthz" -f $par.HostName, $port) -TimeoutSec 5
            $ok = $r.StatusCode -eq 200
        } catch { }
    }
    if (-not $ok) { throw "The web service did not become healthy. See $($par.LogRoot) and the Windows Event Log. Roll back with Rollback-ATM360Web.ps1." }
}

# ---- 6 state ----------------------------------------------------------------------------------------------------------------------------------
Do-Step 'write install-state.json and prune old releases' {
    $state = [ordered]@{ version = $version; release = $release; previousRelease = $previous; port = $port; authMode = $authMode; installedUtc = [DateTime]::UtcNow.ToString('o'); service = $svc }
    $state | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $webRoot 'install-state.json') -Encoding UTF8
    Get-ChildItem (Join-Path $webRoot 'releases') -Directory | Sort-Object Name -Descending | Select-Object -Skip $KeepReleases | Where-Object { $_.FullName -ne $previous } | Remove-Item -Recurse -Force
}
Step "done. Run Verify-ATM360Web.ps1 -ParametersFile $ParametersFile" -DryRun:$DryRun
