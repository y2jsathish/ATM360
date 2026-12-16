#Requires -Version 5.1
<#
.SYNOPSIS
    Read-only verification of an ATM360 DEV server. Prints PASS / WARN / FAIL per check; exit code 1 if any FAIL.

.DESCRIPTION
    Sections (a section is skipped, and says so, when its inputs are not given):
      Configuration  the rendered appsettings of both sites against the DEV rules (Test-DevSiteConfiguration): no secrets, HTTPS only, mutual TLS on the agent site, one status writer
      Windows        services running as their own virtual accounts, listening ports, server certificate and its expiry, DEV CA trust      (Windows only)
      Database       sql\Verify-Database.sql through sqlcmd                                                                               (-SqlServer)
      Endpoints      user site /health/ready; agent site /health/ready WITH the probe client certificate; and the agent site REFUSING a client with no certificate
      End to end     -RunEndToEnd runs tests\Invoke-DN200VEndToEnd.ps1 (replays the DN200V; needs the DEV client PFX, token file and hub probe)
    TLS validation is never switched off. A private CA is passed with -CaCert and only that CA is trusted for the check.
.EXAMPLE
    .\Verify-ATM360Server.ps1 -ParametersFile ..\configuration\server-dev.parameters.json -InstallRoot C:\ATM360 -SqlServer localhost -ProbePfx C:\ATM360\certs\client-DN200V-LAB01.pfx `
        -CaCert C:\ATM360\certs\dev-ca.crt
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$ParametersFile,
    [string]$PackagePath,
    [string]$InstallRoot = 'C:\ATM360',
    [string]$AgentConfig, [string]$UserConfig,
    [string]$SqlServer, [string]$SqlUser, [switch]$SqlTrustServerCertificate,
    [string]$AgentUrl, [string]$UserUrl,
    [string]$ProbePfx, [string]$ProbePfxPasswordEnv = 'ATM360_CLIENT_PFX_PASSWORD', [string]$CaCert,
    [switch]$RunEndToEnd, [string]$TokenFile, [string]$RoguePfx, [string]$HubProbeDll,
    [string]$ReportPath
)
$ErrorActionPreference = 'Stop'
# $PSScriptRoot is empty inside a param() default in Windows PowerShell 5.1, so the default is set here.
if (-not $PackagePath) { $PackagePath = Split-Path $PSScriptRoot -Parent }
. (Join-Path $PSScriptRoot '_DevServerCommon.ps1')
$par = Read-Json $ParametersFile
$r = New-Object System.Collections.Generic.List[object]
function Add($id, $ok, $detail, [switch]$Warn) { $r.Add([pscustomobject]@{ Id = $id; Status = $(if ($ok) { 'PASS' } elseif ($Warn) { 'WARN' } else { 'FAIL' }); Detail = $detail }) }
function Skip($id, $why) { $r.Add([pscustomobject]@{ Id = $id; Status = 'WARN'; Detail = "skipped: $why" }) }
if (-not $AgentUrl) { $AgentUrl = "https://$($par.HostName):$($par.AgentPort)" }
if (-not $UserUrl) { $UserUrl = "https://$($par.HostName):$($par.UserPort)" }

# ---- configuration
foreach ($s in 'Agent', 'User') {
    $path = if ($s -eq 'Agent' -and $AgentConfig) { $AgentConfig } elseif ($s -eq 'User' -and $UserConfig) { $UserConfig } else { Join-Path $InstallRoot "config/$($s.ToLower())/appsettings.Production.json" }
    if (Test-Path -LiteralPath $path) { foreach ($x in Test-DevSiteConfiguration -Site $s -Json (Get-Content -LiteralPath $path -Raw) -AuthMode ([string]$par.AuthMode)) { $r.Add($x) } } else { Add "$s-CFG" $false "No configuration at $path." }
}

# ---- Windows
if ($script:IsWin) {
    $acct = @{}
    foreach ($s in 'Agent', 'User') {
        $name = "ATM360-${s}Site"; $v = Get-CimInstance Win32_Service -Filter "Name='$name'" -ErrorAction SilentlyContinue
        if (-not $v) { Add "$s-SVC-001" $false "Service $name is not installed."; continue }
        Add "$s-SVC-001" ($v.State -eq 'Running') "Service $name is $($v.State)."
        Add "$s-SVC-002" ($v.StartName -eq "NT SERVICE\$name") "Runs as its own virtual account ($($v.StartName))."
        $acct[$s] = $v.StartName
        $port = if ($s -eq 'Agent') { [int]$par.AgentPort } else { [int]$par.UserPort }
        Add "$s-NET-001" ([bool](Get-NetTCPConnection -LocalPort $port -State Listen -ErrorAction SilentlyContinue)) "Listening on TCP $port."
    }
    if ($acct.Count -eq 2) { Add 'SVC-003' ($acct.Agent -ne $acct.User) 'The two sites use different identities.' }
    $cert = Get-ChildItem Cert:\LocalMachine\My | Where-Object { $_.Subject -eq "CN=$($par.ServerCertSubject)" -and $_.HasPrivateKey } | Sort-Object NotAfter -Descending | Select-Object -First 1
    Add 'CERT-001' ([bool]$cert -and $cert.NotAfter -gt (Get-Date).AddDays(14)) $(if ($cert) { "Server certificate $($cert.Thumbprint) expires $($cert.NotAfter.ToString('yyyy-MM-dd')) (needs more than 14 days)." } else { "No server certificate CN=$($par.ServerCertSubject) with a private key in LocalMachine\My." })
    if ($cert) { Add 'CERT-002' ($cert.Verify() -or [bool](Get-ChildItem Cert:\LocalMachine\Root | Where-Object { $_.Subject -like '*ATM360 DEV CA*' })) 'The server certificate chains to a trusted root (or the DEV CA is trusted).' -Warn }
    foreach ($proto in 'TLS 1.0', 'TLS 1.1') { $k = "HKLM:\SYSTEM\CurrentControlSet\Control\SecurityProviders\SCHANNEL\Protocols\$proto\Server"; $ip = Get-ItemProperty $k -ErrorAction SilentlyContinue; $en = if ($ip -and $ip.PSObject.Properties['Enabled']) { $ip.Enabled } else { $null }; Add "TLS-$proto" ($null -ne $en -and $en -eq 0) "$proto is disabled." -Warn }
} else { Skip 'WIN' 'not Windows, so services, certificate store and Schannel were not checked' }

# ---- database
if ($SqlServer) {
    $sa = @('-S', $SqlServer, '-b', '-I', '-W', '-v', "DatabaseName=$($par.Database)", '-i', (Join-Path $PackagePath 'sql/Verify-Database.sql'))
    if ($SqlUser) { $sa += @('-U', $SqlUser) } else { $sa += '-E' }; if ($SqlTrustServerCertificate) { $sa += '-C' }
    $out = & sqlcmd @sa 2>&1; $code = $LASTEXITCODE
    $out | ForEach-Object { Write-Host "       $_" }
    Add 'DB-001' ($code -eq 0) "sql\Verify-Database.sql exit code $code ($(@($out | Where-Object { $_ -match '\bFAIL\b' }).Count) FAIL lines)."
} else { Skip 'DB' '-SqlServer not given' }

# ---- endpoints
Add-Type -AssemblyName System.Net.Http
function New-Probe([string]$Pfx) {
    $h = New-Object System.Net.Http.HttpClientHandler
    if ($Pfx) { $h.ClientCertificates.Add((New-Object Security.Cryptography.X509Certificates.X509Certificate2($Pfx, [Environment]::GetEnvironmentVariable($ProbePfxPasswordEnv)))) | Out-Null }
    if ($CaCert) {
        $ca = New-Object Security.Cryptography.X509Certificates.X509Certificate2($CaCert)
        if (-not ('Atm360Verify.CaTrust' -as [type])) {
            Add-Type -TypeDefinition @'
using System; using System.Net.Http; using System.Net.Security; using System.Security.Cryptography.X509Certificates;
namespace Atm360Verify { public static class CaTrust { public static Func<HttpRequestMessage, X509Certificate2, X509Chain, SslPolicyErrors, bool> For(X509Certificate2 ca) {
  return (rq, cert, chain, err) => { if (err == SslPolicyErrors.None) return true; if (cert == null || (err & ~SslPolicyErrors.RemoteCertificateChainErrors) != 0) return false;
    using (var c = new X509Chain()) { c.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust; c.ChainPolicy.CustomTrustStore.Add(ca); c.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck; return c.Build(new X509Certificate2(cert)); } }; } } }
'@
        }
        $h.ServerCertificateCustomValidationCallback = [Atm360Verify.CaTrust]::For($ca)
    }
    New-Object System.Net.Http.HttpClient($h)
}
function Get-Status($client, [string]$Url) { try { [int]($client.GetAsync($Url).GetAwaiter().GetResult().StatusCode) } catch { 0 } }
$userStatus = Get-Status (New-Probe $null) "$UserUrl/health/ready"
Add 'EP-001' ($userStatus -eq 200) "User site $UserUrl/health/ready -> HTTP $userStatus."
Add 'EP-002' ((Get-Status (New-Probe $null) "$UserUrl/api/v1/atms") -eq 401) 'The user API refuses a request with no token (401).'
if ($ProbePfx) {
    $ok = Get-Status (New-Probe $ProbePfx) "$AgentUrl/health/ready"
    Add 'EP-003' ($ok -eq 200) "Agent site $AgentUrl/health/ready with the probe client certificate -> HTTP $ok."
    $none = Get-Status (New-Probe $null) "$AgentUrl/health/ready"
    Add 'EP-004' ($ok -eq 200 -and $none -ne 200) "Agent site with NO client certificate -> $(if ($none -eq 0) { 'connection refused' } else { "HTTP $none" }) (it must not answer 200)."
} else { Skip 'EP-003' '-ProbePfx not given (the agent site demands a client certificate even for /health)' }

# ---- end to end
if ($RunEndToEnd) {
    if (-not $ProbePfx -or -not $TokenFile) { Add 'E2E' $false '-RunEndToEnd needs -ProbePfx and -TokenFile.' }
    else {
        $e2e = Join-Path $PackagePath 'tests/Invoke-DN200VEndToEnd.ps1'
        $ea = @{ AgentUrl = $AgentUrl; UserUrl = $UserUrl; ClientPfx = $ProbePfx; PfxPasswordEnv = $ProbePfxPasswordEnv; TokenFile = $TokenFile; FixturePath = (Join-Path $PackagePath 'tests/fixtures/dn200v-cim-confirmed-units.json') }
        if ($CaCert) { $ea.CaCert = $CaCert }; if ($RoguePfx) { $ea.RoguePfx = $RoguePfx }; if ($HubProbeDll) { $ea.HubProbeDll = $HubProbeDll }; if ($ReportPath) { $ea.ReportPath = $ReportPath }
        & pwsh -NoProfile -File $e2e @ea; Add 'E2E' ($LASTEXITCODE -eq 0) "Invoke-DN200VEndToEnd.ps1 exit code $LASTEXITCODE (needs short projection timers; see docs\E2E-TEST-CHECKLIST.md)."
    }
}
$fails = Write-Results $r
Write-Host ("`n{0} PASS, {1} WARN, {2} FAIL" -f @($r | Where-Object Status -eq 'PASS').Count, @($r | Where-Object Status -eq 'WARN').Count, $fails)
if ($ReportPath -and -not $RunEndToEnd) { $r | ConvertTo-Json | Set-Content -LiteralPath $ReportPath -Encoding utf8 }
if ($fails -gt 0) { exit 1 }
