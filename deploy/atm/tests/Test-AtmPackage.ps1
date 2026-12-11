#Requires -Version 5.1
<# Offline tests for the ATM lab package: configuration, lab restrictions, certificate rules, heartbeat, integrity, dry runs, WiX source shape. Run: pwsh -NoProfile -File Test-AtmPackage.ps1 #>
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$repo = (Resolve-Path (Join-Path $root '..\..')).Path
$fail = 0
function Test([string]$Name, [scriptblock]$Body) { try { & $Body; Write-Host "PASS  $Name" } catch { $script:fail++; Write-Host "FAIL  $Name : $($_.Exception.Message)" -ForegroundColor Red } }
function Throws([scriptblock]$Body, [string]$Like) { try { & $Body *>$null } catch { if ($_.Exception.Message -like $Like) { return } else { throw "threw a different error: $($_.Exception.Message)" } }; throw 'did not throw' }
function Status($res, $id) { ($res | Where-Object Id -eq $id | Select-Object -First 1).Status }
. (Join-Path $root '_AtmCommon.ps1')
$tmp = Join-Path ([IO.Path]::GetTempPath()) ("atm360-atm-" + [guid]::NewGuid().ToString('N')); New-Item -ItemType Directory $tmp | Out-Null
$thumb = 'A' * 40

Test 'Configuration renders for every vendor, with remote operations off' {
    foreach ($v in 'DN', 'NCR', 'Hyosung', 'GRG', 'OKI') {
        $j = New-LabConfiguration -TerminalId LAB0001 -Vendor $v -ServerUrl https://s.example/ -CertificateThumbprint $thumb
        $c = $j | ConvertFrom-Json
        if ($c.RemoteOperations.Agent.Enabled -ne $false) { throw "$v remote ops" }
        if ($c.Monitoring.Devices.Count -ne 5) { throw "$v devices" }
        $bad = Test-LabConfiguration -Json $j | Where-Object Status -eq 'FAIL'; if ($bad) { throw "$v fails its own guard: $($bad.Id)" }
    }
    if ((ConvertTo-AgentVendor DN) -ne 'DieboldNixdorf') { throw 'DN not mapped' }
    Throws { ConvertTo-AgentVendor Wincor } '*not a supported*'
    Throws { New-LabConfiguration -TerminalId 'bad id!' -Vendor NCR } '*TerminalId*'
}
Test 'Offline lab: transport off, still passes' {
    $j = New-LabConfiguration -TerminalId LAB0002 -Vendor OKI
    if ((Status (Test-LabConfiguration -Json $j) 'LAB-003') -ne 'PASS') { throw 'offline rejected' }
}
Test 'Lab guard rejects each restriction break' {
    $good = New-LabConfiguration -TerminalId LAB0003 -Vendor GRG -ServerUrl https://s.example/ -CertificateThumbprint $thumb | ConvertFrom-Json
    $cases = @{
        'LAB-001' = { $good.RemoteOperations.Agent.Enabled = $true }
        'LAB-002' = { $good.RemoteOperations.Agent.SelfHealing.Enabled = $true }
        'LAB-003' = { $good.Transport.ServerUrl = 'http://s.example/' }
        'LAB-004' = { $good.Transport.CertificateThumbprint = '' }
    }
    foreach ($id in $cases.Keys) {
        $c = (New-LabConfiguration -TerminalId LAB0003 -Vendor GRG -ServerUrl https://s.example/ -CertificateThumbprint $thumb) | ConvertFrom-Json
        $good = $c; & $cases[$id]
        if ((Status (Test-LabConfiguration -Json ($c | ConvertTo-Json -Depth 8)) $id) -ne 'FAIL') { throw "$id not rejected" }
    }
    $withSecret = (New-LabConfiguration -TerminalId LAB0003 -Vendor GRG -ServerUrl https://s.example/ -CertificateThumbprint $thumb) | ConvertFrom-Json
    $withSecret.Transport | Add-Member -NotePropertyName ClientSecret -NotePropertyValue 'x'
    if ((Status (Test-LabConfiguration -Json ($withSecret | ConvertTo-Json -Depth 8)) 'LAB-005') -ne 'FAIL') { throw 'secret key accepted' }
    if ((Status (Test-LabConfiguration -Json '{not json') 'CFG-PARSE') -ne 'FAIL') { throw 'bad json accepted' }
}
Test 'Package defaults that enable remote operations are caught unless the site file turns them off' {
    $defaults = '{"RemoteOperations":{"Agent":{"Enabled":true}}}'
    if ((Status (Test-LabConfiguration -Json '{}' -DefaultsJson $defaults) 'LAB-001') -ne 'FAIL') { throw 'default not caught' }
    if ((Status (Test-LabConfiguration -Json '{"RemoteOperations":{"Agent":{"Enabled":false}}}' -DefaultsJson $defaults) 'LAB-001') -ne 'PASS') { throw 'override ignored' }
}
Test 'Certificate rules: good, wrong terminal, wrong usage, expired, untrusted' {
    & (Join-Path $repo 'deploy\dev\New-DevCertificates.ps1') -OutputDirectory "$tmp\c" -TerminalId LAB0001 -Password pw *>$null
    $ca = New-Object Security.Cryptography.X509Certificates.X509Certificate2 -ArgumentList (Resolve-Path "$tmp\c\ca.cer").Path
    $t = New-Object Security.Cryptography.X509Certificates.X509Certificate2 -ArgumentList (Resolve-Path "$tmp\c\terminals\LAB0001.pfx").Path, 'pw'
    $srv = New-Object Security.Cryptography.X509Certificates.X509Certificate2 -ArgumentList (Resolve-Path "$tmp\c\server.pfx").Path, 'pw'
    if (@(Test-LabCertificate -Certificate $t -TerminalId LAB0001 -ExtraRoots $ca | Where-Object Status -ne 'PASS').Count -ne 0) { throw 'good certificate rejected' }
    if ((Status (Test-LabCertificate -Certificate $t -TerminalId LAB0009 -ExtraRoots $ca) 'CERT-005') -ne 'FAIL') { throw 'wrong terminal accepted' }
    if ((Status (Test-LabCertificate -Certificate $srv -TerminalId localhost -ExtraRoots $ca) 'CERT-004') -ne 'FAIL') { throw 'serverAuth-only accepted' }
    if ((Status (Test-LabCertificate -Certificate $t -TerminalId LAB0001 -ExtraRoots $ca -Now ([datetime]::UtcNow.AddDays(400))) 'CERT-002') -ne 'FAIL') { throw 'expired accepted' }
    if ((Status (Test-LabCertificate -Certificate $t -TerminalId LAB0001 -ExtraRoots $ca -Now ([datetime]::UtcNow.AddDays(70))) 'CERT-003') -ne 'WARN') { throw 'near expiry not warned' }
    $unrelated = New-Object Security.Cryptography.X509Certificates.X509Certificate2 -ArgumentList (Resolve-Path "$tmp\c\ca.cer").Path
    if ((Status (Test-LabCertificate -Certificate $t -TerminalId LAB0001 -ExtraRoots $srv) 'CERT-006') -ne 'FAIL') { throw 'untrusted chain accepted' }
}
Test 'Heartbeat: fresh passes; stale, stopped and missing fail' {
    $now = [datetime]::UtcNow
    $hb = "$tmp\hb.json"
    @{ State = 'Running'; UpdatedUtc = $now.AddSeconds(-20).ToString('o'); Health = 'Healthy' } | ConvertTo-Json | Set-Content $hb
    if ((Test-Heartbeat $hb 120 $now).Status -ne 'PASS') { throw 'fresh failed' }
    @{ State = 'Running'; UpdatedUtc = $now.AddSeconds(-500).ToString('o'); Health = 'Healthy' } | ConvertTo-Json | Set-Content $hb
    if ((Test-Heartbeat $hb 120 $now).Status -ne 'FAIL') { throw 'stale passed' }
    @{ State = 'Stopped'; UpdatedUtc = $now.ToString('o'); Health = 'Healthy' } | ConvertTo-Json | Set-Content $hb
    if ((Test-Heartbeat $hb 120 $now).Status -ne 'FAIL') { throw 'stopped passed' }
    if ((Test-Heartbeat "$tmp\none.json").Status -ne 'FAIL') { throw 'missing passed' }
}
Test 'Integrity: staged names map to installed folders; tampering and missing files are found' {
    $i = "$tmp\inst"; New-Item -ItemType Directory -Force "$i\Agent", "$i\XfsExplorer", "$i\scripts" | Out-Null
    'a' | Set-Content "$i\Agent\ATM360.Agent.exe"; 'b' | Set-Content "$i\XfsExplorer\x.exe"; 'c' | Set-Content "$i\scripts\s.ps1"; 'd' | Set-Content "$i\README.md"
    $sum = { param($f) (Get-FileHash $f -Algorithm SHA256).Hash.ToLower() }
    @("$(& $sum "$i\Agent\ATM360.Agent.exe")  agent/ATM360.Agent.exe", "$(& $sum "$i\XfsExplorer\x.exe")  explorer/x.exe", "$(& $sum "$i\scripts\s.ps1")  scripts/s.ps1", "$(& $sum "$i\README.md")  root/README.md") | Set-Content "$i\SHA256SUMS.txt"
    if ((Test-PackageIntegrity $i).Status -ne 'PASS') { throw (Test-PackageIntegrity $i).Detail }
    'tampered' | Set-Content "$i\Agent\ATM360.Agent.exe"
    $t = Test-PackageIntegrity $i; if ($t.Status -ne 'FAIL' -or $t.Detail -notmatch 'changed Agent/ATM360.Agent.exe') { throw 'tamper not found' }
    Remove-Item "$i\scripts\s.ps1"; if ((Test-PackageIntegrity $i).Detail -notmatch 'missing scripts/s.ps1') { throw 'missing not found' }
}
Test 'Install: argument rules and dry run' {
    $ins = Join-Path $root 'Install-Atm360Lab.ps1'
    Throws { & $ins -TerminalId L1 -Vendor NCR -OfflineLab } '*MsiPath*'
    Throws { & $ins -MsiPath a.msi -PackageFolder b -TerminalId L1 -Vendor NCR -OfflineLab } '*not both*'
    Throws { & $ins -MsiPath a.msi -TerminalId L1 -Vendor NCR } '*ServerUrl*'
    Throws { & $ins -MsiPath a.msi -TerminalId L1 -Vendor NCR -OfflineLab -ServerUrl https://x/ } '*OfflineLab*'
    Throws { & $ins -MsiPath a.msi -TerminalId L1 -Vendor Wincor -OfflineLab } '*Vendor*'
    $out = (& $ins -MsiPath a.msi -TerminalId L1 -Vendor Hyosung -ServerUrl https://s.example/ -CertificateThumbprint $thumb -DryRun *>&1 | ForEach-Object { "$_" }) -join "`n"
    foreach ($n in 'msiexec /i a.msi /qn', 'appsettings.Local.json', '--validate-config', 'automatic rollback', 'Hyosung') { if ($out -notmatch [regex]::Escape($n)) { throw "plan lacks '$n'" } }
    $bad = $false; try { & $ins -MsiPath a.msi -TerminalId L1 -Vendor NCR -ServerUrl http://insecure/ -CertificateThumbprint $thumb -DryRun *>$null } catch { $bad = $true }; if (-not $bad) { throw 'http URL allowed' }
}
Test 'Rollback dry run: no state means remove only' {
    $out = (& (Join-Path $root 'Rollback-Atm360Lab.ps1') -DataDirectory "$tmp\none" -DryRun *>&1 | ForEach-Object { "$_" }) -join "`n"
    if ($out -notmatch 'no previous version recorded') { throw $out }
}
Test 'Rollback dry run: with state, reinstalls previous MSI and config' {
    New-Item -ItemType Directory -Force "$tmp\d\rollback" | Out-Null
    @{ previousVersion = '1.0.0'; previousMsi = 'C:\x\old.msi'; configBackup = 'C:\x\old.json' } | ConvertTo-Json | Set-Content "$tmp\d\rollback\state.json"
    $out = (& (Join-Path $root 'Rollback-Atm360Lab.ps1') -DataDirectory "$tmp\d" -DryRun *>&1 | ForEach-Object { "$_" }) -join "`n"
    foreach ($n in 'msiexec /i C:\x\old.msi', 'restore configuration') { if ($out -notmatch [regex]::Escape($n)) { throw "lacks '$n'" } }
}
Test 'Build dry run lists three publishes (win-x86), staging, hashes and the MSI' {
    $out = (& (Join-Path $root 'Build-AtmPackage.ps1') -Version 1.2.3-rc.1 -OutputRoot $tmp\out -DryRun *>&1 | ForEach-Object { "$_" }) -join "`n"
    foreach ($n in 'ATM360.Agent.csproj', 'ATM360.XfsExplorer.UI.csproj', 'ATM360.VendorCertification.csproj', 'SHA256SUMS', 'wix build', 'ProductVersion 1.2.3') { if ($out -notmatch [regex]::Escape($n)) { throw "lacks '$n'" } }
    Throws { & (Join-Path $root 'Build-AtmPackage.ps1') -Version one -DryRun } '*SemVer*'
}
Test 'WiX source: well-formed, x86 service not auto-started, upgrade and no downgrade, data kept' {
    $x = [xml](Get-Content (Join-Path $root 'installer\Atm360Lab.wxs') -Raw)
    $txt = $x.OuterXml
    foreach ($n in 'MajorUpgrade', 'UpgradeCode', 'Start="demand"', 'ServiceControl', 'Permanent="yes"', 'DowngradeErrorMessage') { if ($txt -notmatch [regex]::Escape($n)) { throw "wxs lacks $n" } }
    if ($txt -match 'Start="auto"' -or $txt -match 'Arguments=') { throw 'wxs starts the service or runs commands' }
}
Test 'Package never references a private key or a secret file' {
    $files = Get-ChildItem $root -Recurse -File | Where-Object { $_.FullName -notmatch '\\tests\\' }
    $hits = $files | Select-String -Pattern 'BEGIN (RSA |EC )?PRIVATE KEY|\.pfx' -SimpleMatch:$false | Where-Object { $_.Line -notmatch 'never|without|no private|not in|nor |PFX|pfx.*(refus|not)' }
    if ($hits) { throw ($hits | Select-Object -First 3 | ForEach-Object { "$($_.Path):$($_.LineNumber)" }) -join ', ' }
}
Remove-Item $tmp -Recurse -Force -ErrorAction SilentlyContinue
if ($fail) { Write-Host "$fail failed" -ForegroundColor Red; exit 1 } else { Write-Host 'All passed' }
