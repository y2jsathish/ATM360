#Requires -Version 5.1
<#
.SYNOPSIS
    Runs the DN200V replay (tests\Invoke-DN200VEndToEnd.ps1) against THIS installed DEV server, then puts everything back.
.DESCRIPTION
    The replay plays the DN200V agent (terminal DN200V-LAB01) with its DEV client certificate: heartbeat, five device statuses, hardware events, the
    confirmed CIM units 5/8/9/10, replay of a batch, a dashboard (SignalR) listener, then a silent/disconnected/reconnected sequence. It does not touch XFS
    hardware and sends no financial command. It cannot prove that the real Agent 0.3.0 has transport enabled; that is a separate manual step.

    What this script does, in order:
      1  mints a short-lived DEV token from C:\ATM360\certs\signing.key (token file is deleted at the end)
      2  reads the client/rogue certificate passwords from C:\ATM360\certs\passwords.txt (asks you if that file is gone); they live in this process only
      3  gives the user site short status timers (Interval 2 s, Silent 10 s, Disconnected 20 s) through the service's environment, restarts it, waits for /health/ready
      4  runs the replay with the DEV CA as the only extra trusted root (server certificate validation stays ON)
      5  ALWAYS (even after an error): removes the short timers, restarts the user site, waits for /health/ready, deletes the token file
    Run it from an elevated PowerShell. It writes the JSON result to C:\ATM360\logs\e2e-results-<time>.json and exits with the replay's exit code.
    The replay writes test heartbeats, events and alerts for DN200V-LAB01 into the lab database. Run it BEFORE the real agent is connected, or accept that history.
.EXAMPLE
    powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\scripts\Invoke-ReplayOnThisServer.ps1
#>
[CmdletBinding()]
param(
    [string]$ParametersFile = 'C:\ATM360\server-dev.parameters.json',
    [string]$InstallRoot = 'C:\ATM360',
    [string]$PackagePath,
    [string]$UserServiceName = 'ATM360-UserSite',
    [string]$TerminalId = 'DN200V-LAB01'
)
$ErrorActionPreference = 'Stop'
if (-not $PackagePath) { $PackagePath = Split-Path $PSScriptRoot -Parent }   # $PSScriptRoot is empty in a 5.1 param() default
. (Join-Path $PSScriptRoot '_DevServerCommon.ps1')

if (-not ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'Run this from an elevated (Administrator) PowerShell: it restarts the user site service.' }
$pwsh = (Get-Command pwsh.exe -ErrorAction SilentlyContinue).Source
if (-not $pwsh) { $pwsh = Join-Path $env:ProgramFiles 'PowerShell\7\pwsh.exe'; if (-not (Test-Path $pwsh)) { throw 'The replay needs PowerShell 7 (winget install Microsoft.PowerShell).' } }

$par = Read-Json $ParametersFile
$certs = Join-Path $InstallRoot 'certs'
$agentUrl = "https://$($par.HostName):$($par.AgentPort)"; $userUrl = "https://$($par.HostName):$($par.UserPort)"
$keyFile = Join-Path $certs 'signing.key'; $caFile = Join-Path $certs 'dev-ca.crt'
$clientPfx = Join-Path $certs "client-$TerminalId.pfx"; $roguePfx = Join-Path $certs "rogue-$TerminalId.pfx"
foreach ($f in $keyFile, $caFile, $clientPfx) { if (-not (Test-Path -LiteralPath $f)) { throw "Missing $f. It is created by ATM360-Setup.exe." } }
$probe = Join-Path $PackagePath 'tests\hubprobe\ATM360.HubProbe.dll'; $e2e = Join-Path $PackagePath 'tests\Invoke-DN200VEndToEnd.ps1'; $fixture = Join-Path $PackagePath 'tests\fixtures\dn200v-cim-confirmed-units.json'
foreach ($f in $e2e, $fixture) { if (-not (Test-Path -LiteralPath $f)) { throw "Missing $f in the package." } }
$logDir = Join-Path $InstallRoot 'logs'; New-Item -ItemType Directory -Force -Path $logDir | Out-Null
$report = Join-Path $logDir ("e2e-results-{0:yyyyMMdd-HHmmss}.json" -f (Get-Date))
$tokenFile = Join-Path $certs 'replay-token.tmp'
$svcKey = "HKLM:\SYSTEM\CurrentControlSet\Services\$UserServiceName"

function Read-PfxPassword([string]$Name) {
    $pf = Join-Path $certs 'passwords.txt'
    if (Test-Path -LiteralPath $pf) { $line = Get-Content -LiteralPath $pf | Where-Object { $_ -like "$Name=*" } | Select-Object -First 1; if ($line) { return $line.Substring($Name.Length + 1) } }
    $s = Read-Host -AsSecureString "Password of $Name (it was in passwords.txt)"
    [Runtime.InteropServices.Marshal]::PtrToStringAuto([Runtime.InteropServices.Marshal]::SecureStringToBSTR($s))
}
function Wait-UserSiteReady {
    foreach ($round in 1..3) {
        foreach ($i in 1..30) {
            try { $h = Invoke-WebRequest -Uri "$userUrl/health/ready" -UseBasicParsing -TimeoutSec 5; if ($h.StatusCode -eq 200) { return $true } } catch { Start-Sleep -Seconds 2 } }
        if ($round -lt 3) { Write-Host "  not ready yet; restarting $UserServiceName" -ForegroundColor Yellow; Restart-Service $UserServiceName -Force -ErrorAction SilentlyContinue }
    }
    $false
}
function Restart-UserSite {
    foreach ($attempt in 1..3) {
        try { Restart-Service $UserServiceName -Force -ErrorAction Stop; return }
        catch { Write-Host "  restart attempt $attempt of 3 did not succeed: $($_.Exception.Message)" -ForegroundColor Yellow; Start-Sleep -Seconds 5; if ((Get-Service $UserServiceName).Status -eq 'Running') { return } } }
    throw "$UserServiceName would not start."
}

$originalEnv = @((Get-ItemProperty -Path $svcKey).Environment)
$exit = 1
try {
    Write-Host '[1/5] minting a DEV token'
    $token = & (Join-Path $PSScriptRoot 'New-DevToken.ps1') -SigningKey ((Get-Content -LiteralPath $keyFile -Raw).Trim()) -User 'replay.test' -Minutes 60
    Set-Content -LiteralPath $tokenFile -Value $token -Encoding ascii -NoNewline

    Write-Host '[2/5] reading the certificate passwords (kept in this process only)'
    $clientSecret = Read-PfxPassword "client-$TerminalId.pfx"; [Environment]::SetEnvironmentVariable('ATM360_CLIENT_PFX_PASSWORD', $clientSecret, 'Process')
    $roguePfxArg = @()
    if (Test-Path -LiteralPath $roguePfx) { $rogueSecret = Read-PfxPassword "rogue-$TerminalId.pfx"; [Environment]::SetEnvironmentVariable('ATM360_ROGUE_PFX_PASSWORD', $rogueSecret, 'Process'); $roguePfxArg = @('-RoguePfx', $roguePfx, '-RoguePfxPasswordEnv', 'ATM360_ROGUE_PFX_PASSWORD') }

    Write-Host '[3/5] short status timers on the user site (restored at the end)'
    $short = @('StatusProjection__Interval=00:00:02', 'StatusProjection__SilentAfter=00:00:10', 'StatusProjection__DisconnectedAfter=00:00:20')
    $kept = @($originalEnv | Where-Object { $_ -and $_ -notmatch '^StatusProjection__' })
    Set-ItemProperty -Path $svcKey -Name Environment -Value ($kept + $short) -Type MultiString
    Restart-UserSite
    if (-not (Wait-UserSiteReady)) { throw "The user site did not become ready at $userUrl/health/ready. See $InstallRoot\logs\user." }

    Write-Host "[4/5] running the replay (this takes a few minutes; the first InService can take about 80 s)"
    $args = @('-NoProfile', '-File', $e2e, '-AgentUrl', $agentUrl, '-UserUrl', $userUrl, '-ClientPfx', $clientPfx, '-PfxPasswordEnv', 'ATM360_CLIENT_PFX_PASSWORD',
              '-CaCert', $caFile, '-TokenFile', $tokenFile, '-TerminalId', $TerminalId, '-FixturePath', $fixture, '-ReportPath', $report) + $roguePfxArg
    if (Test-Path -LiteralPath $probe) { $args += @('-HubProbeDll', $probe) }
    & $pwsh @args
    $exit = $LASTEXITCODE
}
finally {
    Write-Host '[5/5] putting the user site back to its normal timers'
    Remove-Item -LiteralPath $tokenFile -Force -ErrorAction SilentlyContinue
    Remove-Item Env:\ATM360_CLIENT_PFX_PASSWORD, Env:\ATM360_ROGUE_PFX_PASSWORD -ErrorAction SilentlyContinue
    try {
        Set-ItemProperty -Path $svcKey -Name Environment -Value $originalEnv -Type MultiString
        Restart-UserSite
        if (Wait-UserSiteReady) { Write-Host '  user site is healthy again with its normal settings.' } else { Write-Host "  WARNING: the user site is not ready; look at $InstallRoot\logs\user" -ForegroundColor Red }
    } catch { Write-Host "  WARNING: could not restore the user site: $($_.Exception.Message). Original service environment: $($originalEnv -join '; ')" -ForegroundColor Red }
}
Write-Host ''
Write-Host "Replay exit code $exit. Result file: $report"
exit $exit
