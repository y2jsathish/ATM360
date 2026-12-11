#Requires -Version 5.1
<# Offline tests for versioning, release manifests and plans, upgrade/rollback/offline packages, and the pipeline files. Run: pwsh -NoProfile -File Test-Release.ps1 #>
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$repo = (Resolve-Path (Join-Path $root '..\..')).Path
$fail = 0
function Test([string]$Name, [scriptblock]$Body) { try { & $Body; Write-Host "PASS  $Name" } catch { $script:fail++; Write-Host "FAIL  $Name : $($_.Exception.Message)" -ForegroundColor Red } }
function Throws([scriptblock]$Body, [string]$Like) { try { & $Body *>$null } catch { if ($_.Exception.Message -like $Like) { return } else { throw "threw a different error: $($_.Exception.Message)" } }; throw 'did not throw' }
. (Join-Path $root '_ReleaseCommon.ps1')
$pwsh = (Get-Process -Id $PID).Path
$tmp = Join-Path ([IO.Path]::GetTempPath()) ("atm360-rel-" + [guid]::NewGuid().ToString('N')); New-Item -ItemType Directory $tmp | Out-Null
$gv = Join-Path $repo 'deploy\Get-Version.ps1'

Test 'Versioning: CI and release modes, tag must match deploy/VERSION, MSI version is three fields' {
    $vf = Join-Path $tmp 'VERSION'; '1.4.0-rc.1' | Set-Content $vf
    $ci = & $gv -Mode CI -BuildNumber 57 -VersionFile $vf | ConvertFrom-Json
    if ($ci.Version -ne '1.4.0-rc.1-ci.57' -or $ci.MsiVersion -ne '1.4.0' -or $ci.IsRelease) { throw "ci: $($ci | ConvertTo-Json -Compress)" }
    $rel = & $gv -Mode Release -Tag 'v1.4.0-rc.1' -VersionFile $vf | ConvertFrom-Json
    if ($rel.Version -ne '1.4.0-rc.1' -or -not $rel.IsRelease -or -not $rel.IsPreRelease) { throw 'release' }
    Throws { & $gv -Mode Release -Tag 'v1.4.1' -VersionFile $vf } '*does not match*'
    Throws { & $gv -Mode Release -VersionFile $vf } '*needs -Tag*'
    '1.4' | Set-Content $vf; Throws { & $gv -VersionFile $vf } '*not SemVer*'
    '1.4.0' | Set-Content $vf; Throws { & $gv -BuildNumber 'a b' -VersionFile $vf } '*not allowed*'
    if ((& $gv -Mode Release -Tag v1.4.0 -VersionFile $vf -Quiet) -ne '1.4.0') { throw 'quiet' }
    $real = & $gv -Mode CI -BuildNumber 1 | ConvertFrom-Json; if (-not $real.Version) { throw 'repo VERSION unreadable' }
}

# two fake layouts: database unchanged, server and lab changed, dev changed
function New-FakeLayout($version, $serverBytes, $labBytes) {
    $l = Join-Path $tmp "artifacts\$version"
    foreach ($d in 'database', 'server', 'lab', 'dev') { New-Item -ItemType Directory -Force -Path "$l\$d" | Out-Null }
    Set-Content "$l\database\ATM360-database-$version.zip" 'database-same'
    Set-Content "$l\server\ATM360-server-$version.zip" $serverBytes
    Set-Content "$l\lab\ATM360-lab-$version-win-x86.msi" $labBytes
    Set-Content "$l\dev\ATM360-dev-$version.zip" "dev-$version"
    New-ReleaseManifest -LayoutRoot $l -Version $version | ConvertTo-Json -Depth 6 | Set-Content "$l\RELEASE-MANIFEST.json"
}
New-FakeLayout '1.0.0' 'server-a' 'lab-a'; New-FakeLayout '1.1.0' 'server-b' 'lab-b'

Test 'Manifest: kinds, hashes, unsigned flag; comparison finds the changed kinds' {
    $m = Get-Content "$tmp\artifacts\1.1.0\RELEASE-MANIFEST.json" -Raw | ConvertFrom-Json
    $kinds = ($m.artifacts | ForEach-Object kind | Sort-Object) -join ','
    if ($kinds -ne 'database,dev,lab-msi,server') { throw $kinds }
    if ($m.signed -ne $false) { throw 'must say unsigned' }
    $f = Get-Content "$tmp\artifacts\1.0.0\RELEASE-MANIFEST.json" -Raw | ConvertFrom-Json
    $c = Compare-ReleaseManifests $f $m
    if (($c | Where-Object Changed | ForEach-Object Kind | Sort-Object) -join ',' -ne 'dev,lab-msi,server') { throw 'changed set wrong' }
    if ((($c | Where-Object Kind -eq 'database').Changed)) { throw 'database should be unchanged' }
}
Test 'Upgrade plan: database skipped when unchanged, user nodes before agent site, lab in waves, smoke tests last' {
    $m1 = Get-Content "$tmp\artifacts\1.0.0\RELEASE-MANIFEST.json" -Raw | ConvertFrom-Json; $m2 = Get-Content "$tmp\artifacts\1.1.0\RELEASE-MANIFEST.json" -Raw | ConvertFrom-Json
    $p = New-ReleasePlan -Direction Upgrade -FromVersion 1.0.0 -ToVersion 1.1.0 -Changes (Compare-ReleaseManifests $m1 $m2)
    $titles = @($p.steps | ForEach-Object title)
    if (@($titles | Where-Object { $_ -like 'No database package change*' }).Count -ne 1) { throw 'database not skipped' }
    $iu = [array]::FindIndex($titles, [Predicate[string]] { param($t) $t -like 'Upgrade the user site*' }); $ia = [array]::FindIndex($titles, [Predicate[string]] { param($t) $t -like 'Upgrade the agent site*' })
    if ($iu -lt 0 -or $ia -lt $iu) { throw 'agent site must follow the user site' }
    if (-not ($titles -like 'Roll the agent out in waves*')) { throw 'no wave step' }
    if ($titles[-1] -notlike 'Run the smoke tests*') { throw 'smoke tests last' }
    if (-not ($p.steps | Where-Object { $_.ifItFails -match 'Rollback-Atm360Server' })) { throw 'no rollback hint' }
    if ((ConvertTo-PlanMarkdown $p) -notmatch '## 1\. \[Before\]') { throw 'markdown' }
}
Test 'Rollback plan: servers first, database restore last and only as a deliberate step' {
    $m1 = Get-Content "$tmp\artifacts\1.1.0\RELEASE-MANIFEST.json" -Raw | ConvertFrom-Json; $m2 = Get-Content "$tmp\artifacts\1.0.0\RELEASE-MANIFEST.json" -Raw | ConvertFrom-Json
    $p = New-ReleasePlan -Direction Rollback -FromVersion 1.1.0 -ToVersion 1.0.0 -Changes (Compare-ReleaseManifests $m1 $m2)
    $ph = @($p.steps | ForEach-Object phase)
    if ($ph[0] -ne 'Before' -or $ph[-1] -ne 'After') { throw 'phases' }
    $db = [array]::IndexOf($ph, 'Database'); $sv = [array]::IndexOf($ph, 'Server')
    if ($sv -lt 0 -or $db -lt $sv) { throw 'servers must come before the database step' }
    if (($p.steps | Where-Object phase -eq 'Database').command -notmatch 'ConfirmDatabaseName') { throw 'restore not guarded' }
}
Test 'Plan package: only changed artifacts, sums verify, tampering is caught' {
    $o = Join-Path $tmp 'packages'
    & (Join-Path $root 'New-ReleasePlanPackage.ps1') -Direction Upgrade -FromVersion 1.0.0 -ToVersion 1.1.0 -ArtifactsRoot "$tmp\artifacts" -OutputRoot $o *>$null
    $p = Join-Path $o 'ATM360-upgrade-1.0.0-to-1.1.0'
    if (-not (Test-Path "$p.zip")) { throw 'no zip' }
    foreach ($f in 'UPGRADE-PLAN.md', 'UPGRADE-PLAN.json', 'SHA256SUMS.txt') { if (-not (Test-Path "$p\$f")) { throw "missing $f" } }
    if (Test-Path "$p\artifacts\database") { throw 'unchanged database artifact was packaged' }
    if (-not (Test-Path "$p\artifacts\server\ATM360-server-1.1.0.zip")) { throw 'changed server artifact missing' }
    & $pwsh -NoProfile -File (Join-Path $root 'Verify-ReleasePackage.ps1') -Root $p *>$null; if ($LASTEXITCODE -ne 0) { throw "verify exit $LASTEXITCODE" }
    Add-Content "$p\artifacts\server\ATM360-server-1.1.0.zip" 'x'; & $pwsh -NoProfile -File (Join-Path $root 'Verify-ReleasePackage.ps1') -Root $p *>$null; if ($LASTEXITCODE -ne 1) { throw 'tamper not caught' }
    Set-Content "$p\extra.txt" 'x'; Throws { & (Join-Path $root 'New-ReleasePlanPackage.ps1') -Direction Upgrade -FromVersion 1.0.0 -ToVersion 1.0.0 -ArtifactsRoot "$tmp\artifacts" -OutputRoot $o } '*same version*'
    Throws { & (Join-Path $root 'New-ReleasePlanPackage.ps1') -Direction Rollback -FromVersion 9.9.9 -ToVersion 1.0.0 -ArtifactsRoot "$tmp\artifacts" -OutputRoot $o } '*No release manifest*'
}
Test 'Rollback package carries the OLDER artifacts' {
    $o = Join-Path $tmp 'packages'
    & (Join-Path $root 'New-ReleasePlanPackage.ps1') -Direction Rollback -FromVersion 1.1.0 -ToVersion 1.0.0 -ArtifactsRoot "$tmp\artifacts" -OutputRoot $o *>$null
    $p = Join-Path $o 'ATM360-rollback-1.1.0-to-1.0.0'
    if (-not (Test-Path "$p\artifacts\server\ATM360-server-1.0.0.zip") -or (Test-Path "$p\artifacts\server\ATM360-server-1.1.0.zip")) { throw 'wrong direction' }
    if (-not (Test-Path "$p\ROLLBACK-PLAN.md")) { throw 'no plan' }
}
Test 'Offline package: refuses missing prerequisites and a wrong hash; builds when complete' {
    $pre = Join-Path $tmp 'pre'; New-Item -ItemType Directory $pre | Out-Null
    $o = Join-Path $tmp 'offline'
    Throws { & (Join-Path $root 'New-OfflinePackage.ps1') -Version 1.1.0 -ArtifactsRoot "$tmp\artifacts" -PrerequisitesPath $pre -OutputRoot $o } '*missing required prerequisite*'
    Set-Content "$pre\dotnet-hosting-10.0.0-win.exe" 'hosting'; Set-Content "$pre\sqlcmd-1.8.msi" 'sqlcmd'
    & (Join-Path $root 'New-OfflinePackage.ps1') -Version 1.1.0 -ArtifactsRoot "$tmp\artifacts" -PrerequisitesPath $pre -OutputRoot $o *>$null
    $p = Join-Path $o 'ATM360-offline-1.1.0'
    foreach ($f in 'prerequisites\dotnet-hosting-10.0.0-win.exe', 'server\ATM360-server-1.1.0.zip', 'Verify-ReleasePackage.ps1', 'README-OFFLINE.md', 'RELEASE-MANIFEST.json') { if (-not (Test-Path "$p\$f")) { throw "missing $f" } }
    & $pwsh -NoProfile -File "$p\Verify-ReleasePackage.ps1" *>$null; if ($LASTEXITCODE -ne 0) { throw 'offline package fails its own verifier' }
}
Test 'Release layout: dry run lists the four builds; refuses to rebuild an existing version' {
    $out = (& (Join-Path $root 'New-ReleaseLayout.ps1') -Version 7.7.7 -OutputRoot "$tmp\none" -DryRun *>&1 | ForEach-Object { "$_" }) -join "`n"
    foreach ($n in 'Build-DatabasePackage', 'Build-DevPackage', 'Build-AtmPackage', 'Publish-Atm360Server', 'RELEASE-MANIFEST') { if ($out -notmatch $n) { throw "lacks $n" } }
    New-Item -ItemType Directory -Force "$tmp\exists\7.7.7" | Out-Null
    Throws { & (Join-Path $root 'New-ReleaseLayout.ps1') -Version 7.7.7 -OutputRoot "$tmp\exists" } '*already exists*'
}
Test 'Pipelines: valid YAML, gated deployments, tag-checked release, dry run default, no secrets' {
    $py = Get-Command python3 -ErrorAction SilentlyContinue
    if ($py) {
        foreach ($f in '.github/workflows/ci.yml', '.github/workflows/release.yml', '.github/workflows/deploy.yml', 'azure-pipelines.yml') {
            & $py.Source -c "import yaml,sys; yaml.safe_load(open(sys.argv[1]))" (Join-Path $repo $f); if ($LASTEXITCODE -ne 0) { throw "$f is not valid YAML" }
        }
    } else { Write-Host '  (python3 not found: YAML parse skipped)' }
    $rel = Get-Content (Join-Path $repo '.github/workflows/release.yml') -Raw
    if ($rel -notmatch 'Get-Version.ps1 -Mode Release') { throw 'release must check the tag' }
    if ($rel -notmatch '--draft') { throw 'release must be a draft' }
    $dep = Get-Content (Join-Path $repo '.github/workflows/deploy.yml') -Raw
    if ($dep -notmatch 'environment: \$\{\{ inputs.environment \}\}') { throw 'deploy needs an environment gate' }
    if ($dep -notmatch '(?s)dry_run:.*default: true') { throw 'dry_run must default to true' }
    $az = Get-Content (Join-Path $repo 'azure-pipelines.yml') -Raw
    foreach ($e in 'environment: LAB', 'environment: UAT', 'environment: PRODUCTION') { if ($az -notmatch [regex]::Escape($e)) { throw "azure lacks $e" } }
    foreach ($f in '.github/workflows/ci.yml', '.github/workflows/release.yml', '.github/workflows/deploy.yml', 'azure-pipelines.yml') {
        $t = Get-Content (Join-Path $repo $f) -Raw; if ($t -match '(?i)password\s*[:=]\s*[^\s$]' -or $t -match 'secrets\.[A-Za-z_]+') { throw "$f references a secret value" }
    }
}
Test 'Server MSI source: well-formed, file layout only (no service, no custom action, no IIS)' {
    $t = (Get-Content (Join-Path $repo 'deploy\server\installer\Atm360Server.wxs') -Raw); $null = [xml]$t
    foreach ($n in 'MajorUpgrade', 'UpgradeCode', 'DowngradeErrorMessage', 'Files Include') { if ($t -notmatch $n) { throw "lacks $n" } }
    if ($t -match '<ServiceInstall|<CustomAction|<iis:|WebSite') { throw 'the server MSI must not configure services or IIS' }
}
Remove-Item $tmp -Recurse -Force -ErrorAction SilentlyContinue
if ($fail) { Write-Host "$fail failed" -ForegroundColor Red; exit 1 } else { Write-Host 'All passed' }
