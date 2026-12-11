#Requires -Version 5.1
<# Offline tests for the server package: configuration generation and production rules, install/rollback/publish dry runs, verify exit codes, example files. Run: pwsh -NoProfile -File Test-ServerPackage.ps1 #>
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$fail = 0
function Test([string]$Name, [scriptblock]$Body) { try { & $Body; Write-Host "PASS  $Name" } catch { $script:fail++; Write-Host "FAIL  $Name : $($_.Exception.Message)" -ForegroundColor Red } }
function Throws([scriptblock]$Body, [string]$Like) { try { & $Body *>$null } catch { if ($_.Exception.Message -like $Like) { return } else { throw "threw a different error: $($_.Exception.Message)" } }; throw 'did not throw' }
function St($res, $id) { ($res | Where-Object Id -eq $id | Select-Object -First 1).Status }
. (Join-Path $root '_ServerCommon.ps1')
$tmp = Join-Path ([IO.Path]::GetTempPath()) ("atm360-srv-" + [guid]::NewGuid().ToString('N')); New-Item -ItemType Directory $tmp | Out-Null
function Params($env) { $p = Get-Content (Join-Path $root "environments\$env.parameters.json") -Raw | ConvertFrom-Json; $p.Authority = 'https://login.bank.test/realms/atm360'; $p }
function Cfg($site, $env) { New-SiteConfiguration -Site $site -Parameters (Params $env) -ExamplesRoot $root -NodeName NODE1 }
function Mut($json, [scriptblock]$edit) { $o = $json | ConvertFrom-Json; & $edit $o; $o | ConvertTo-Json -Depth 12 }

Test 'Generated configuration passes every rule for lab, uat and production, both sites' {
    foreach ($e in 'lab', 'uat', 'production') { foreach ($s in 'User', 'Agent') {
        $multi = (Params $e).UserNodes -gt 1
        $res = Test-SiteConfiguration -Site $s -Json (Cfg $s $e) -Environment ((Get-Culture).TextInfo.ToTitleCase($e)) -MultiNode:$multi
        $bad = $res | Where-Object Status -eq 'FAIL'; if ($bad) { throw "$e/$s : $(($bad | ForEach-Object { $_.Id }) -join ', ')" }
    } }
}
Test 'Generated configuration holds no secret: integrated auth, no password, no Redis connection string' {
    foreach ($s in 'User', 'Agent') { $j = Cfg $s production
        if ($j -match '(?i)password|pwd=|"ConnectionString"|secret') { throw "$s config mentions a secret-like value" }
        if ($j -notmatch 'Integrated Security=SSPI') { throw 'not integrated' } }
    if ((Cfg User production) -notmatch 'MultiSubnetFailover=True') { throw 'listener settings missing' }
}
Test 'Sites are different: user has worker + engines, agent has ingest only' {
    $u = Cfg User production | ConvertFrom-Json; $a = Cfg Agent production | ConvertFrom-Json
    if (-not $u.ConnectionStrings.Worker -or $u.ConnectionStrings.Worker -eq $u.ConnectionStrings.Atm360) { throw 'user worker string' }
    if ($a.ConnectionStrings.Worker) { throw 'agent has a worker string' }
    if ($u.Api.Features.Ingest -or -not $a.Api.Features.Ingest -or $a.Api.Features.Api) { throw 'features' }
    if ($u.Live.Backplane -ne 'Redis' -or $u.Live.Redis.PSObject.Properties['ConnectionString']) { throw 'backplane' }
}
Test 'Rules reject each production violation' {
    $u = Cfg User production; $a = Cfg Agent production
    $cases = @(
        @('User', 'USR-001', (Mut $u { param($o) $o.Api.Features.Ingest = $true })),
        @('User', 'SQL-002', (Mut $u { param($o) $o.ConnectionStrings.Atm360 += ';Password=hunter2' })),
        @('User', 'SQL-003', (Mut $u { param($o) $o.ConnectionStrings.Atm360 = $o.ConnectionStrings.Atm360.Replace('TrustServerCertificate=False', 'TrustServerCertificate=True') })),
        @('User', 'API-001', (Mut $u { param($o) $o.Api.Features.OpenApi = $true })),
        @('User', 'API-002', (Mut $u { param($o) $o.Api.Auth | Add-Member -NotePropertyName DevelopmentSigningKey -NotePropertyValue ('k' * 40) })),
        @('User', 'USR-002', (Mut $u { param($o) $o.Api.Auth.Authority = 'https://login.example.com/x' })),
        @('User', 'USR-003', (Mut $u { param($o) $o.Api.Auth.RequireHttpsMetadata = $false })),
        @('User', 'USR-004', (Mut $u { param($o) $o.ConnectionStrings.Worker = $o.ConnectionStrings.Atm360 })),
        @('User', 'USR-Alerting', (Mut $u { param($o) $o.Alerting.Enabled = $false })),
        @('User', 'USR-BP', (Mut $u { param($o) $o.Live.Backplane = 'None' })),
        @('Agent', 'AGT-001', (Mut $a { param($o) $o.Api.Features.Api = $true })),
        @('Agent', 'AGT-002', (Mut $a { param($o) $o.ConnectionStrings.Worker = 'Server=x' })),
        @('Agent', 'AGT-Alerting', (Mut $a { param($o) $o.Alerting.Enabled = $true })),
        @('Agent', 'AGT-REV', (Mut $a { param($o) $o.Api.Auth.AgentRevocationMode = 'NoCheck' })))
    foreach ($c in $cases) {
        $res = Test-SiteConfiguration -Site $c[0] -Json $c[2] -Environment Production -MultiNode
        if ((St $res "$($c[0])-$($c[1])") -ne 'FAIL') { throw "$($c[1]) not rejected (got $(St $res "$($c[0])-$($c[1])"))" }
    }
    if ((St (Test-SiteConfiguration -Site Agent -Json (Mut $a { param($o) $o.Api.Auth.AgentRevocationMode = 'NoCheck' }) -Environment Lab) 'Agent-AGT-REV') -ne 'WARN') { throw 'NoCheck should only warn in Lab' }
    if ((St (Test-SiteConfiguration -Site User -Json '{bad' ) 'User-PARSE') -ne 'FAIL') { throw 'bad json accepted' }
}
Test 'Install: validates before any change, refuses shared or built-in identities, dry run lists the plan' {
    $pkg = Join-Path $tmp 'pkg'; New-Item -ItemType Directory $pkg | Out-Null; '1.2.3' | Set-Content "$pkg\VERSION"
    $pf = Join-Path $tmp 'prod.json'; (Params production) | ConvertTo-Json -Depth 5 | Set-Content $pf
    $ins = Join-Path $root 'Install-Atm360Server.ps1'
    $common = @{ PackagePath = $pkg; Environment = 'Production'; ParametersFile = $pf; UserHost = 'atm.bank.test'; UserCertThumbprint = ('A' * 40); AgentHost = 'ingest.bank.test'; AgentCertThumbprint = ('B' * 40) }
    Throws { & $ins @common -Site Both -UserPoolIdentity 'CORP\svc$' -AgentPoolIdentity 'CORP\svc$' -DryRun } '*different pool identities*'
    Throws { & $ins @common -Site User -UserPoolIdentity 'NT AUTHORITY\NETWORK SERVICE' -DryRun } '*dedicated account*'
    Throws { & $ins @common -Site User -DryRun } '*needs*'
    Throws { & $ins @common -Environment Lab -Site User -UserPoolIdentity 'CORP\u$' -DryRun } '*parameters file is for*'
    $placeholder = Join-Path $tmp 'ph.json'; (Get-Content (Join-Path $root 'environments\production.parameters.json') -Raw) | Set-Content $placeholder
    $ph = @{ PackagePath = $pkg; Environment = 'Production'; ParametersFile = $placeholder; UserHost = 'a'; UserCertThumbprint = 'A'; AgentHost = 'b'; AgentCertThumbprint = 'B' }
    Throws { & $ins @ph -Site User -UserPoolIdentity 'CORP\u$' -DryRun } '*Nothing was changed*'
    $out = (& $ins @common -Site Both -UserPoolIdentity 'CORP\svc-user$' -AgentPoolIdentity 'CORP\svc-agent$' -DryRun *>&1 | ForEach-Object { "$_" }) -join "`n"
    foreach ($n in 'releases\1.2.3', 'No Managed Code', 'Require SSL + Require client certificate', 'Require SSL, ignore client certificates', 'WebSockets on', 'https binding only') { if ($out -notmatch [regex]::Escape($n)) { throw "plan lacks '$n'" } }
}
Test 'Verify -ConfigOnly: exit 0 on good files, exit 1 on a broken one' {
    $d = Join-Path $tmp 'cfg'; New-Item -ItemType Directory $d | Out-Null
    Cfg User production | Set-Content "$d\user.json"; Cfg Agent production | Set-Content "$d\agent.json"
    $v = Join-Path $root 'Verify-Atm360Server.ps1'
    & (Get-Process -Id $PID).Path -NoProfile -File $v -ConfigOnly -MultiNode -UserConfig "$d\user.json" -AgentConfig "$d\agent.json" *>$null; if ($LASTEXITCODE -ne 0) { throw "good config exit $LASTEXITCODE" }
    (Mut (Cfg User production) { param($o) $o.Api.Features.OpenApi = $true }) | Set-Content "$d\user.json"
    & (Get-Process -Id $PID).Path -NoProfile -File $v -ConfigOnly -MultiNode -UserConfig "$d\user.json" -AgentConfig "$d\agent.json" *>$null; if ($LASTEXITCODE -ne 1) { throw "bad config exit $LASTEXITCODE" }
}
Test 'Rollback and publish dry runs' {
    $o = (& (Join-Path $root 'Rollback-Atm360Server.ps1') -Site User -SitesRoot "$tmp\none" -DryRun *>&1 | ForEach-Object { "$_" }) -join "`n"; if ($o -notmatch 'previous release') { throw $o }
    $o = (& (Join-Path $root 'Publish-Atm360Server.ps1') -Version 1.2.3 -OutputRoot "$tmp\out" -DryRun *>&1 | ForEach-Object { "$_" }) -join "`n"
    foreach ($n in 'ATM360.Api', 'win-x64', 'SHA256SUMS') { if ($o -notmatch [regex]::Escape($n)) { throw "publish plan lacks $n" } }
    Throws { & (Join-Path $root 'Publish-Atm360Server.ps1') -Version nope -DryRun } '*SemVer*'
}
Test 'Environment parameter files: valid, placeholders only, no secret keys' {
    foreach ($e in 'lab', 'uat', 'production') { $t = Get-Content (Join-Path $root "environments\$e.parameters.json") -Raw; $null = $t | ConvertFrom-Json; if ($t -match '(?i)"[^"]*(password|secret|token|key)[^"]*"\s*:') { throw "$e has a secret-like key" } }
    if ((Get-Content (Join-Path $root 'environments\production.parameters.json') -Raw | ConvertFrom-Json).UserNodes -lt 2) { throw 'production should have two or more user nodes' }
}
Test 'Load balancer example is TCP pass-through (no TLS termination)' {
    $t = Get-Content (Join-Path $root 'lb\haproxy.cfg.example') -Raw
    if ($t -notmatch '(?m)^\s*mode\s+tcp') { throw 'not tcp mode' }
    if ($t -match '(?m)^\s*bind\s+\S+\s+ssl') { throw 'terminates TLS' }
}
Test 'Redis example is accepted by redis-server (skipped if not installed)' {
    $rs = Get-Command redis-server -ErrorAction SilentlyContinue; if (-not $rs) { Write-Host '  (redis-server not found, skipped)'; return }
    $conf = (Get-Content (Join-Path $root 'redis\redis.conf.example')) | Where-Object { $_ -notmatch '^\s*(tls-|port |include |bind )' } | ForEach-Object { $_ -replace '\s+#.*$', '' }
    $f = Join-Path $tmp 'redis.conf'; ($conf + 'port 6399', 'bind 127.0.0.1') | Set-Content $f
    $p = Start-Process -FilePath $rs.Source -ArgumentList $f -PassThru -RedirectStandardOutput "$tmp\redis.out" -RedirectStandardError "$tmp\redis.err"
    Start-Sleep -Seconds 2
    $alive = -not $p.HasExited; if ($alive) { $p.Kill() }
    if (-not $alive) { throw ("redis-server rejected the config: " + (Get-Content "$tmp\redis.out", "$tmp\redis.err" -Raw)) }
}
Test 'SQL scripts: static checks (checksum, log chain every 15 min, primary-replica guard, no passwords)' {
    $b = Get-Content (Join-Path $root 'sql\Create-BackupJobs.sql') -Raw
    foreach ($n in 'CHECKSUM', 'RESTORE VERIFYONLY', 'fn_hadr_is_primary_replica', 'BACKUP LOG', '4, 1, 4, 15') { if ($b -notmatch [regex]::Escape($n)) { throw "backup jobs lack $n" } }
    $c = Get-Content (Join-Path $root 'sql\Configure-SqlServer.sql') -Raw
    foreach ($n in 'RECOVERY FULL', 'TRUSTWORTHY OFF', 'PAGE_VERIFY CHECKSUM') { if ($c -notmatch [regex]::Escape($n)) { throw "configure lacks $n" } }
    foreach ($f in 'Create-BackupJobs.sql', 'Configure-SqlServer.sql') { if ((Get-Content (Join-Path $root "sql\$f") -Raw) -match '(?i)password\s*=') { throw "$f has a password" } }
    $o = (& (Join-Path $root 'Test-Restore.ps1') -Server S -BackupDirectory '\\b\atm360' -DataPath 'E:\r\' -DryRun *>&1 | ForEach-Object { "$_" }) -join ' '
    foreach ($n in 'DBCC CHECKDB', 'aud.usp_VerifyAuditChain', 'drop ATM360_RestoreTest') { if ($o -notmatch [regex]::Escape($n)) { throw "restore plan lacks $n" } }
    Throws { & (Join-Path $root 'Test-Restore.ps1') -Server S -BackupDirectory x -DataPath y -TargetDatabase ATM360 -DryRun } '*must not be the source*'
}
Remove-Item $tmp -Recurse -Force -ErrorAction SilentlyContinue
if ($fail) { Write-Host "$fail failed" -ForegroundColor Red; exit 1 } else { Write-Host 'All passed' }
