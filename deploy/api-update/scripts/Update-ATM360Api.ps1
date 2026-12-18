#Requires -Version 5.1
<#
.SYNOPSIS
    Updates the ATM360.Api program of the User site (port 5002, default) and optionally the Agent site (5001) to the release in this package.
.DESCRIPTION
    Files only. It does NOT touch the database, certificates, signing keys, service accounts, service environment variables, firewall or ports.
    Per site: new immutable release folder <InstallRoot>\<site>\releases\<version> (the old one stays), settings copied from the CURRENT release,
    stop service, repoint the 'current' junction, start, wait for /health/ready. If the site is not healthy it points the junction back to the previous
    release and starts it again (automatic rollback), then exits with an error.
    The Agent site receives agents' data: leave it alone (default) unless you need a change there. Update -Site User first.
    -DryRun prints the plan and changes nothing. NOT EXECUTED on Windows by the environment that wrote it: run -DryRun first.
.EXAMPLE
    .\Update-ATM360Api.ps1 -DryRun
    .\Update-ATM360Api.ps1 -HostName desktop-8fpju0l
#>
[CmdletBinding()]
param(
    [ValidateSet('User', 'Agent', 'Both')][string]$Site = 'User',
    [string]$InstallRoot = 'C:\ATM360',
    [string]$HostName = [Environment]::MachineName,
    [int]$AgentPort = 5001, [int]$UserPort = 5002,
    [string]$PackagePath,
    [int]$HealthTimeoutSeconds = 90,
    [switch]$DryRun
)
$ErrorActionPreference = 'Stop'
if (-not $PackagePath) { $PackagePath = Split-Path $PSScriptRoot -Parent }
$isWin = ($PSVersionTable.PSVersion.Major -lt 6) -or $IsWindows
$version = (Get-Content -LiteralPath (Join-Path $PackagePath 'VERSION') -Raw).Trim()
$svc = @{ Agent = 'ATM360-AgentSite'; User = 'ATM360-UserSite' }
$port = @{ Agent = $AgentPort; User = $UserPort }
$sites = switch ($Site) { 'Both' { 'User', 'Agent' } default { , $Site } }
$journal = Join-Path $InstallRoot 'logs/api-update.jsonl'
function Say([string]$t) { Write-Host "[ATM360 api update] $(if ($DryRun) { '[dry run] ' })$t" }
function Journal([string]$o, [string]$t) { $d = Split-Path $journal -Parent; if (-not (Test-Path $d)) { New-Item -ItemType Directory -Force -Path $d | Out-Null }; Add-Content -LiteralPath $journal -Value (([ordered]@{ utc = [DateTime]::UtcNow.ToString('o'); user = [Environment]::UserName; outcome = $o; text = $t } | ConvertTo-Json -Compress)) }

Say "package $version, sites: $($sites -join ', '), install root $InstallRoot"
if (-not (Test-Path (Join-Path $PackagePath 'api/ATM360.Api.dll'))) { throw "The package is incomplete: api\ATM360.Api.dll is missing under $PackagePath." }
if (-not $isWin) { if ($DryRun) { Write-Warning 'Not Windows: only the plan is printed.' } else { throw 'This script needs Windows Server.' } }
elseif (-not $DryRun) {
    $admin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
    if (-not $admin) { throw 'Run from an elevated (administrator) PowerShell.' }
}
# preflight: everything the update relies on must already exist (this script never installs anything)
foreach ($s in $sites) {
    $root = Join-Path $InstallRoot ($s.ToLower()); $cur = Join-Path $root 'current'
    if ($isWin -or -not $DryRun) {
        if (-not (Get-Service $svc[$s] -ErrorAction SilentlyContinue)) { throw "Service $($svc[$s]) not found. This package updates an existing install; it does not install one." }
        if (-not (Test-Path (Join-Path $cur 'ATM360.Api.exe'))) { throw "$cur\ATM360.Api.exe not found: the site is not installed the way the DEV installer lays it out." }
    }
}
foreach ($s in $sites) {
    $root = Join-Path $InstallRoot ($s.ToLower()); $cur = Join-Path $root 'current'; $name = $svc[$s]
    $rel = Join-Path $root "releases/$version"
    if (Test-Path $rel) { $rel = Join-Path $root ("releases/{0}-{1}" -f $version, (Get-Date -Format 'yyyyMMddHHmm')) }
    Say "[$s] new release $rel (copy of api\); settings copied from the running release; service $name restarted; health https://${HostName}:$($port[$s])/health/ready; automatic rollback if it fails"
    if ($DryRun) { continue }
    $previous = (Get-Item $cur).Target; if ($previous -is [array]) { $previous = $previous[0] }
    if (-not $previous) { throw "$cur is not a junction to a release folder; refusing to continue." }
    Journal 'start' "[$s] $previous -> $rel"
    New-Item -ItemType Directory -Force -Path $rel | Out-Null
    & robocopy (Join-Path $PackagePath 'api') $rel /E /R:2 /W:2 /NFL /NDL /NJH /NJS /NP | Out-Null
    if ($LASTEXITCODE -ge 8) { throw "robocopy failed ($LASTEXITCODE). Nothing was changed on the running site." }
    $global:LASTEXITCODE = 0
    foreach ($f in 'appsettings.Production.json', 'appsettings.Development.json') {
        $src = Join-Path $previous $f
        if (Test-Path -LiteralPath $src) { Copy-Item -LiteralPath $src (Join-Path $rel $f) -Force }
        elseif ($f -eq 'appsettings.Production.json') { throw "The running release has no $f; cannot carry the settings over. Nothing was changed on the running site." } }
    function Switch-To([string]$target) {
        Stop-Service $name -Force -ErrorAction SilentlyContinue
        if (Test-Path $cur) { cmd /c rmdir `"$cur`" | Out-Null }
        cmd /c mklink /J `"$cur`" `"$target`" | Out-Null
        foreach ($i in 1..3) { try { Start-Service $name -ErrorAction Stop; break } catch { Start-Sleep -Seconds 5; if ((Get-Service $name).Status -eq 'Running') { break } } }
    }
    function Wait-Ready { $url = "https://${HostName}:$($port[$s])/health/ready"; $deadline = (Get-Date).AddSeconds($HealthTimeoutSeconds)
        while ((Get-Date) -lt $deadline) { try { $r = Invoke-WebRequest -Uri $url -UseBasicParsing -TimeoutSec 5; if ($r.StatusCode -eq 200) { return $true } } catch { }; Start-Sleep -Seconds 3 }; return $false }
    Switch-To $rel
    if (Wait-Ready) { Say "[$s] healthy on release $rel. The previous release $previous is kept for rollback."; Journal 'ok' "[$s] now on $rel" }
    else {
        Write-Host "[ATM360 api update] [$s] NOT healthy within $HealthTimeoutSeconds s. Rolling back to $previous." -ForegroundColor Red
        Switch-To $previous
        if (Wait-Ready) { Journal 'rolled-back' "[$s] back on $previous" } else { Journal 'failed' "[$s] rollback target did not become healthy either" }
        throw "[$s] update failed and was rolled back (see $journal and the site log). The database was not touched."
    }
}
if (-not $DryRun) { Say 'Done. Run scripts\Verify-ATM360ApiUpdate.ps1 -ApiToken <token> to check the new routes.' }
