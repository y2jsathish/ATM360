#Requires -Version 5.1
<# Offline tests for the Agent-only production package: configuration guard, install layout, dry runs, WiX source shape. Run: pwsh -NoProfile -File Test-AgentOnlyPackage.ps1 #>
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$fail = 0
function Test([string]$Name, [scriptblock]$Body) { try { & $Body; Write-Host "PASS  $Name" } catch { $script:fail++; Write-Host "FAIL  $Name : $($_.Exception.Message)" -ForegroundColor Red } }
function Throws([scriptblock]$Body, [string]$Like) { try { & $Body *>$null } catch { if ($_.Exception.Message -like $Like) { return } else { throw "threw a different error: $($_.Exception.Message)" } }; throw 'did not throw' }
function Status($res, $id) { ($res | Where-Object Id -eq $id | Select-Object -First 1).Status }
. (Join-Path $root '_AgentOnlyCommon.ps1')
$tmp = Join-Path ([IO.Path]::GetTempPath()) ("atm360-agentonly-" + [guid]::NewGuid().ToString('N')); New-Item -ItemType Directory $tmp | Out-Null
$example = Get-Content -LiteralPath (Join-Path $root 'appsettings.AgentOnly.example.json') -Raw
function Mutate([scriptblock]$Change) { $c = $example | ConvertFrom-Json; & $Change $c; $c | ConvertTo-Json -Depth 8 }

Test 'The example site configuration passes the production guard' {
    $bad = Test-AgentOnlyConfiguration -Json $example | Where-Object Status -eq 'FAIL'
    if ($bad) { throw "example fails: $($bad.Id -join ', ')" }
}
Test 'The guard rejects each unsafe configuration' {
    $cases = [ordered]@{
        'AGT-002 http'      = @('AGT-002', { param($c) $c.Transport.ServerUrl = 'http://atm360.example/' })
        'AGT-003 thumbprint' = @('AGT-003', { param($c) $c.Transport.CertificateThumbprint = 'not-a-thumbprint' })
        'AGT-001 agent id'  = @('AGT-001', { param($c) $c.Agent.AgentId = 'bad id!' })
        'AGT-006 logical'   = @('AGT-006', { param($c) $c.Monitoring.Devices[0].LogicalName = '' })
    }
    foreach ($k in $cases.Keys) {
        $id, $change = $cases[$k]
        if ((Status (Test-AgentOnlyConfiguration -Json (Mutate $change)) $id) -ne 'FAIL') { throw "$k not rejected" }
    }
    $withSecret = $example | ConvertFrom-Json; $withSecret.Transport | Add-Member -NotePropertyName ClientSecret -NotePropertyValue 'x'
    if ((Status (Test-AgentOnlyConfiguration -Json ($withSecret | ConvertTo-Json -Depth 8)) 'AGT-004') -ne 'FAIL') { throw 'secret key accepted' }
    if ((Status (Test-AgentOnlyConfiguration -Json '{not json') 'AGT-PARSE') -ne 'FAIL') { throw 'bad json accepted' }
}
Test 'Remote operations are allowed on a production site, but not without a transport' {
    $on = Mutate { param($c) $c.RemoteOperations.Agent.Enabled = $true }
    if (@(Test-AgentOnlyConfiguration -Json $on | Where-Object Status -eq 'FAIL').Count -ne 0) { throw 'remote operations with a transport rejected' }
    $offline = $example | ConvertFrom-Json; $offline.Transport.Enabled = $false; $offline.RemoteOperations.Agent.Enabled = $true
    if ((Status (Test-AgentOnlyConfiguration -Json ($offline | ConvertTo-Json -Depth 8)) 'AGT-002') -ne 'FAIL') { throw 'remote operations without a transport accepted' }
}
Test 'Layout check: the Agent alone passes, lab content fails' {
    $ok = Join-Path $tmp 'ok'; New-Item -ItemType Directory $ok | Out-Null; Set-Content (Join-Path $ok 'ATM360.Agent.exe') 'x'
    if (@(Test-AgentOnlyLayout -InstallPath $ok | Where-Object Status -eq 'FAIL').Count -ne 0) { throw 'clean install rejected' }
    foreach ($lab in 'XfsExplorer', 'VendorCertification', 'vendor-lab', 'XfsSimulator') {
        $d = Join-Path $tmp "bad-$lab"; New-Item -ItemType Directory (Join-Path $d $lab) -Force | Out-Null; Set-Content (Join-Path $d 'ATM360.Agent.exe') 'x'
        if ((Status (Test-AgentOnlyLayout -InstallPath $d) 'LAY-002') -ne 'FAIL') { throw "$lab not detected" }
    }
    $none = Join-Path $tmp 'none'; New-Item -ItemType Directory $none | Out-Null
    if ((Status (Test-AgentOnlyLayout -InstallPath $none) 'LAY-001') -ne 'FAIL') { throw 'missing exe not detected' }
}
Test 'Build dry run publishes only the Agent and builds the Agent MSI' {
    $out = (& (Join-Path $root 'Build-AgentOnlyPackage.ps1') -Version 1.2.3-rc.1 -OutputRoot (Join-Path $tmp 'out') -DryRun *>&1 | ForEach-Object { "$_" }) -join "`n"
    if ($out -notmatch 'ATM360\.Agent') { throw 'no agent publish' }
    if ($out -match 'XfsExplorer|VendorCertification') { throw 'lab project in the build plan' }
    if ($out -notmatch 'Atm360Agent\.wxs' -or $out -notmatch 'ProductVersion 1\.2\.3') { throw 'wix step missing or version wrong' }
    Throws { & (Join-Path $root 'Build-AgentOnlyPackage.ps1') -Version one -DryRun } '*SemVer*'
}
Test 'Install dry run validates the configuration first and changes nothing' {
    $good = Join-Path $tmp 'good.json'; Set-Content $good $example
    $out = (& (Join-Path $root 'Install-Atm360AgentOnly.ps1') -MsiPath a.msi -ConfigPath $good -DataDirectory (Join-Path $tmp 'data') -DryRun *>&1 | ForEach-Object { "$_" }) -join "`n"
    foreach ($n in 'msiexec /i', '--validate-config', 'automatic rollback', 'agent-only-state.json') { if ($out -notmatch [regex]::Escape($n)) { throw "plan lacks '$n'" } }
    if (Test-Path (Join-Path $tmp 'data')) { throw 'dry run created the data directory' }
    $badFile = Join-Path $tmp 'bad.json'; Set-Content $badFile (Mutate { param($c) $c.Transport.ServerUrl = 'http://insecure/' })
    Throws { & (Join-Path $root 'Install-Atm360AgentOnly.ps1') -MsiPath a.msi -ConfigPath $badFile -DryRun } '*not acceptable*'
}
Test 'Rollback dry run explains both cases' {
    $none = (& (Join-Path $root 'Rollback-Atm360AgentOnly.ps1') -DataDirectory (Join-Path $tmp 'nodata') -DryRun *>&1 | ForEach-Object { "$_" }) -join "`n"
    if ($none -notmatch 'no previous version recorded') { throw 'first-install case missing' }
    $d = Join-Path $tmp 'withstate'; New-Item -ItemType Directory (Join-Path $d 'rollback') -Force | Out-Null
    Set-Content (Join-Path $d 'rollback\agent-only-state.json') '{"previousVersion":"1.0.0","previousMsi":"C:\\x\\a.msi","configBackup":"C:\\x\\c.json"}'
    $with = (& (Join-Path $root 'Rollback-Atm360AgentOnly.ps1') -DataDirectory $d -DryRun *>&1 | ForEach-Object { "$_" }) -join "`n"
    if ($with -notmatch 'msiexec /i C:\\x\\a\.msi') { throw 'previous MSI not planned' }
}
Test 'WiX source: Agent only, own UpgradeCode, never starts the service, refuses the lab product' {
    $x = [xml](Get-Content (Join-Path $root 'installer\Atm360Agent.wxs') -Raw)
    foreach ($c in @($x.SelectNodes('//comment()'))) { [void]$c.ParentNode.RemoveChild($c) }
    $txt = $x.OuterXml
    foreach ($n in 'MajorUpgrade', 'UpgradeCode', 'Start="demand"', 'ServiceControl', 'Permanent="yes"', 'DowngradeErrorMessage', 'Launch', 'LABINSTALLED') { if ($txt -notmatch [regex]::Escape($n)) { throw "wxs lacks $n" } }
    if ($txt -match 'Start="auto"' -or $txt -match 'Arguments=') { throw 'wxs starts the service or runs commands' }
    foreach ($n in 'explorer', 'certification', 'simulator', 'vendor-lab') { if ($txt -match $n) { throw "wxs includes lab content: $n" } }
    $lab = (Get-Content (Join-Path $root 'installer\Atm360Lab.wxs') -Raw)
    $a = [regex]::Match($txt, 'UpgradeCode="([^"]+)"').Groups[1].Value; $b = [regex]::Match($lab, 'UpgradeCode="([^"]+)"').Groups[1].Value
    if (-not $a -or $a -eq $b) { throw 'UpgradeCode missing or shared with the lab MSI' }
    if ($lab -notmatch 'AGENTONLYINSTALLED') { throw 'the lab MSI does not refuse an Agent-only machine' }
}
Remove-Item $tmp -Recurse -Force -ErrorAction SilentlyContinue
if ($fail) { Write-Host "$fail test(s) failed." -ForegroundColor Red; exit 1 } else { Write-Host 'All tests passed.' }
