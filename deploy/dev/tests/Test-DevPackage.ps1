#Requires -Version 5.1
<# Offline tests for the developer package. No SQL Server, Docker or .NET SDK needed. Run: pwsh -NoProfile -File Test-DevPackage.ps1 #>
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$fail = 0
function Test([string]$Name, [scriptblock]$Body) { try { & $Body; Write-Host "PASS  $Name" } catch { $script:fail++; Write-Host "FAIL  $Name : $($_.Exception.Message)" -ForegroundColor Red } }
$tmp = Join-Path ([IO.Path]::GetTempPath()) ("atm360-dev-" + [guid]::NewGuid().ToString('N')); New-Item -ItemType Directory $tmp | Out-Null
. (Join-Path $root '_DevCommon.ps1')

Test 'Certificates: CA, server, terminals; chain validates; EKU and subject right' {
    & (Join-Path $root 'New-DevCertificates.ps1') -OutputDirectory "$tmp\certs" -TerminalId T1, T2 -Password 'pw-for-test' *>$null
    foreach ($f in 'ca.cer', 'ca.pfx', 'server.pfx', 'terminals\T1.pfx', 'terminals\T2.pfx', 'password.txt') { if (-not (Test-Path "$tmp\certs\$f")) { throw "missing $f" } }
    $ca = New-Object Security.Cryptography.X509Certificates.X509Certificate2 -ArgumentList (Resolve-Path "$tmp\certs\ca.cer").Path
    $t = New-Object Security.Cryptography.X509Certificates.X509Certificate2 -ArgumentList (Resolve-Path "$tmp\certs\terminals\T1.pfx").Path, 'pw-for-test'
    if ($t.Subject -ne 'CN=T1') { throw "subject $($t.Subject)" }
    if (-not $t.HasPrivateKey) { throw 'no private key' }
    $chain = New-Object Security.Cryptography.X509Certificates.X509Chain
    $chain.ChainPolicy.RevocationMode = 'NoCheck'; $chain.ChainPolicy.TrustMode = 'CustomRootTrust'
    [void]$chain.ChainPolicy.CustomTrustStore.Add($ca)
    if (-not $chain.Build($t)) { throw "chain failed: $($chain.ChainStatus.StatusInformation)" }
    $eku = $t.Extensions | Where-Object { $_ -is [Security.Cryptography.X509Certificates.X509EnhancedKeyUsageExtension] }
    if ($eku.EnhancedKeyUsages[0].Value -ne '1.3.6.1.5.5.7.3.2') { throw 'not clientAuth' }
}
Test 'Token: HS256 signature verifies and claims match what the API reads' {
    $key = 'k' * 40
    $jwt = & (Join-Path $root 'New-DevToken.ps1') -SigningKey $key -User alice -Roles Operator, Viewer
    $h, $p, $s = $jwt -split '\.'
    $hmac = New-Object Security.Cryptography.HMACSHA256 -ArgumentList (, [Text.Encoding]::UTF8.GetBytes($key))
    $expect = [Convert]::ToBase64String($hmac.ComputeHash([Text.Encoding]::ASCII.GetBytes("$h.$p"))).TrimEnd('=').Replace('+', '-').Replace('/', '_')
    if ($s -ne $expect) { throw 'signature mismatch' }
    $pad = $p.Replace('-', '+').Replace('_', '/'); while ($pad.Length % 4) { $pad += '=' }
    $c = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($pad)) | ConvertFrom-Json
    if ($c.preferred_username -ne 'alice' -or $c.roles.Count -ne 2 -or $c.atm360_scope_all -ne 'true') { throw 'claims wrong' }
    $short = $false; try { & (Join-Path $root 'New-DevToken.ps1') -SigningKey short } catch { $short = $true }; if (-not $short) { throw 'short key accepted' }
}
Test 'Config template renders valid JSON, escapes backslashes, rejects unfilled placeholders' {
    $v = @{ ConnectionString = 'Server=x;Password=a"b'; Backplane = 'None'; SigningKey = 'k' * 40; LogDirectory = 'C:\logs\api'; ServerPfx = 'C:\c\server.pfx'; CertPassword = 'pw' }
    $j = Render-Template (Join-Path $root 'appsettings.Development.template.json') $v | ConvertFrom-Json
    if ($j.Kestrel.Endpoints.Https.Certificate.Path -ne 'C:\c\server.pfx') { throw 'path mangled' }
    if ($j.Api.Auth.AgentRevocationMode -ne 'NoCheck' -or -not $j.Api.Features.Ingest) { throw 'dev settings missing' }
    $bad = $false; try { Render-Template (Join-Path $root 'appsettings.Development.template.json') @{ Backplane = 'None' } | Out-Null } catch { $bad = $true }; if (-not $bad) { throw 'placeholder not caught' }
}
Test 'Setup dry run changes nothing and lists the steps' {
    $before = Test-Path (Join-Path $root '.local')
    $out = & (Join-Path $root 'Setup-DevWorkstation.ps1') -DryRun -WithRedis *>&1 | ForEach-Object { "$_" }
    $txt = $out -join "`n"
    foreach ($needle in 'New-DevCertificates', 'docker compose', 'redis', '00_Create_Database', '99_Validate', '-C ', 'This was a dry run') { if ($txt -notmatch [regex]::Escape($needle)) { throw "missing '$needle'" } }
    if (Test-Path (Join-Path $script:Repo 'src\Server\ATM360.Api\appsettings.Development.json')) { throw 'wrote the API config in a dry run' }
}
Test 'Start-DevStack dry run names both processes' {
    $out = (& (Join-Path $root 'Start-DevStack.ps1') -DryRun *>&1 | ForEach-Object { "$_" }) -join "`n"
    if ($out -notmatch 'API' -or $out -notmatch 'simulator') { throw $out }
}
Test 'Compose file is valid (needs docker compose; skipped if absent)' {
    if (-not (Get-Command docker -ErrorAction SilentlyContinue)) { Write-Host '  (docker not found, skipped)'; return }
    $env:ATM360_DEV_SA_PASSWORD = 'x'
    & docker compose -f (Join-Path $root 'docker-compose.dev.yml') --profile redis config -q 2>&1 | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'docker compose config failed' }
    Remove-Item Env:\ATM360_DEV_SA_PASSWORD
}
Test 'Launch files are valid JSON' { foreach ($f in 'ATM360.slnLaunch', 'src\Server\ATM360.Api\Properties\launchSettings.json', 'src\Simulator\ATM360.XfsSimulator\Properties\launchSettings.json') { $null = Get-Content (Join-Path $script:Repo $f) -Raw | ConvertFrom-Json } }
Test 'Developer ZIP: built, no secrets, carries scripts and db' {
    & (Join-Path $root 'Build-DevPackage.ps1') -Version 9.9.9-test -OutputRoot "$tmp\out" *>$null
    $p = "$tmp\out\ATM360-dev-9.9.9-test"
    foreach ($f in 'deploy\dev\Setup-DevWorkstation.ps1', 'deploy\database\Deploy-Database.ps1', 'db\00_Create_Database.sql', 'SHA256SUMS.txt') { if (-not (Test-Path "$p\$f")) { throw "missing $f" } }
    if (-not (Test-Path "$p.zip")) { throw 'no zip' }
    if (Get-ChildItem $p -Recurse -Include *.pfx, sa-password.txt) { throw 'secret in package' }
}
Remove-Item $tmp -Recurse -Force -ErrorAction SilentlyContinue
if ($fail) { Write-Host "$fail failed" -ForegroundColor Red; exit 1 } else { Write-Host 'All passed' }
