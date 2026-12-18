#Requires -Version 5.1
<# Offline tests for the database package scripts: no SQL Server, no sqlcmd. Uses -DryRun. Run: pwsh -NoProfile -File Test-DatabasePackage.ps1 #>
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$fail = 0
function Test([string]$Name, [scriptblock]$Body) {
    try { & $Body; Write-Host "PASS  $Name" } catch { $script:fail++; Write-Host "FAIL  $Name : $($_.Exception.Message)" -ForegroundColor Red }
}
function Throws([scriptblock]$Body, [string]$Like) {
    try { & $Body *>$null } catch { if ($_.Exception.Message -like $Like) { return } else { throw "threw a different error: $($_.Exception.Message)" } }
    throw 'did not throw'
}
function Files([string[]]$Lines) { $Lines | Where-Object { $_ -like '`[dry run`]*' } | ForEach-Object { if ($_ -match '-i (\S+)$') { Split-Path $Matches[1] -Leaf } } }
$tmp = Join-Path ([IO.Path]::GetTempPath()) ("atm360-dbpkg-" + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $tmp | Out-Null
$d = @{ Server = 'SQLTEST'; DatabaseName = 'ATM360'; DryRun = $true; LogDirectory = $tmp }

Test 'Create order matches db/README (00-09, 11-35, 99, users, verify)' {
    $out = & (Join-Path $root 'Deploy-Database.ps1') -Mode Create -Environment Lab @d -DataPath 'D:\d\' -LogPath 'L:\l\' -AgentSiteLogin a -UserSiteLogin b -WorkerLogin b *>&1 | ForEach-Object { "$_" }
    $f = @(Files $out)
    $expected = @(0..9 | ForEach-Object { (Get-ChildItem (Join-Path $root '..\..\db') -Filter ('{0:00}_*.sql' -f $_) | Where-Object Name -notlike '10_*').Name }) + @(11..35 | ForEach-Object { (Get-ChildItem (Join-Path $root '..\..\db') -Filter ('{0:00}_*.sql' -f $_)).Name }) + '99_Validate.sql', 'Create-DatabaseUsers.sql', 'Verify-Deployment.sql'
    if (($f -join ',') -ne ($expected -join ',')) { throw "got: $($f -join ', ')" }
}
Test 'Upgrade backs up first, runs only the re-runnable scripts (12-32) then 99 and verify' {
    $out = & (Join-Path $root 'Deploy-Database.ps1') -Mode Upgrade -Environment Production @d -BackupFile 'D:\b\x.bak' *>&1 | ForEach-Object { "$_" }
    $f = @(Files $out)
    if ($f[0] -ne 'Backup-Database.sql') { throw "first was $($f[0])" }
    if ($f | Where-Object { $_ -match '^0\d_' }) { throw 'a first-install script ran in Upgrade' }
    if ($f[-2] -ne '99_Validate.sql' -or $f[-1] -ne 'Verify-Deployment.sql') { throw 'validate/verify not last' }
    if (@($f | Where-Object { $_ -match '^(1[2-9]|2\d|3[0-2])_' }).Count -ne 21) { throw 'expected 21 re-runnable scripts' }
}
Test 'Dev sample data is refused outside Dev' {
    Throws { & (Join-Path $root 'Deploy-Database.ps1') -Mode Create -Environment Production @d -DataPath x -LogPath y -IncludeDevSeed } '*Dev only*'
    Throws { & (Join-Path $root 'Deploy-Database.ps1') -Mode Create -Environment Lab @d -DataPath x -LogPath y -IncludeDevSeed } '*Dev only*'
}
Test 'Dev sample data runs in Dev' {
    $out = & (Join-Path $root 'Deploy-Database.ps1') -Mode Create -Environment Dev @d -DataPath x -LogPath y -IncludeDevSeed *>&1 | ForEach-Object { "$_" }
    if (@(Files $out) -notcontains '10_Sample_Data_DEV_ONLY.sql') { throw 'seed missing' }
}
Test 'Upgrade without a backup is refused in Production and needs a path elsewhere' {
    Throws { & (Join-Path $root 'Deploy-Database.ps1') -Mode Upgrade -Environment Production @d -SkipBackup } '*not allowed*'
    Throws { & (Join-Path $root 'Deploy-Database.ps1') -Mode Upgrade -Environment Uat @d } '*BackupFile*'
}
Test 'Dev-only options and trust-server-certificate are guarded' {
    Throws { & (Join-Path $root 'Deploy-Database.ps1') -Mode Create -Environment Lab @d -DataPath x -LogPath y -SkipVerify } '*Dev only*'
    Throws { & (Join-Path $root 'Deploy-Database.ps1') -Mode Create -Environment Production @d -DataPath x -LogPath y -SkipAgentJobs } '*Dev and Lab only*'
    Throws { & (Join-Path $root 'Deploy-Database.ps1') -Mode Create -Environment Production @d -DataPath x -LogPath y -TrustServerCertificate } '*Dev and Lab only*'
}
Test 'Dev create: small files script, no 09, no verify, -C passed' {
    $out = & (Join-Path $root 'Deploy-Database.ps1') -Mode Create -Environment Dev @d -DataPath x -LogPath y -DevSmallFiles -SkipAgentJobs -SkipVerify -TrustServerCertificate *>&1 | ForEach-Object { "$_" }
    $f = @(Files $out)
    if ($f -contains '09_Agent_Jobs.sql' -or $f -contains 'Verify-Deployment.sql') { throw 'skip switches ignored' }
    if (($out | Where-Object { $_ -like '`[dry run`]*00_Create*' }) -notmatch ' -C ') { throw '-C missing' }
    $tmpScript = Join-Path $tmp 'small.sql'
    . (Join-Path $root '_Common.ps1'); New-SmallFilesScript (Join-Path $root '..\..\db\00_Create_Database.sql') $tmpScript
    $s = Get-Content $tmpScript -Raw
    if ($s -match 'SIZE = (2|16|8|4)GB' -or $s -notmatch 'SIZE = 64MB') { throw 'sizes not rewritten' }
}
Test 'Small DEV files are allowed in Lab (SQL Express limit) and refused in Production' {
    $out = & (Join-Path $root 'Deploy-Database.ps1') -Mode Create -Environment Lab @d -DataPath x -LogPath y -DevSmallFiles *>&1 | ForEach-Object { "$_" }
    if (@(Files $out) -notcontains '00_Create_Database.sql') { throw 'Create did not run in Lab with -DevSmallFiles' }
    Throws { & (Join-Path $root 'Deploy-Database.ps1') -Mode Create -Environment Production @d -DataPath x -LogPath y -DevSmallFiles } '*Dev and Lab only*'
}
Test 'Create without paths is refused' { Throws { & (Join-Path $root 'Deploy-Database.ps1') -Mode Create -Environment Lab @d } '*DataPath*' }
Test 'Rollback needs the database name typed twice' {
    Throws { & (Join-Path $root 'Rollback-Database.ps1') -Server S -DatabaseName ATM360 -BackupFile x -ConfirmDatabaseName OTHER -DryRun } '*does not match*'
    $out = & (Join-Path $root 'Rollback-Database.ps1') -Server S -DatabaseName ATM360 -BackupFile x -ConfirmDatabaseName ATM360 -DryRun -LogDirectory $tmp *>&1 | ForEach-Object { "$_" }
    if (@(Files $out) -ne 'Restore-Database.sql') { throw 'restore script not run' }
}
Test 'Package build: complete, no dev seed by default, hashes present, dev seed opt-in' {
    $o = Join-Path $tmp 'out'
    & (Join-Path $root 'Build-DatabasePackage.ps1') -Version 9.9.9-test -OutputRoot $o *>$null
    $p = Join-Path $o 'ATM360-database-9.9.9-test'
    if (Test-Path (Join-Path $p 'db\10_Sample_Data_DEV_ONLY.sql')) { throw 'dev seed leaked into the default package' }
    foreach ($f in 'db\00_Create_Database.sql', 'db\99_Validate.sql', 'deploy-sql\Verify-Deployment.sql', 'sql\Restore-Database.sql', 'SHA256SUMS.txt', 'Deploy-Database.ps1') { if (-not (Test-Path (Join-Path $p $f))) { throw "missing $f" } }
    if (-not (Test-Path "$p.zip")) { throw 'no zip' }
    $line = (Get-Content (Join-Path $p 'SHA256SUMS.txt'))[0]; $h, $rel = $line -split '  ', 2
    if ((Get-FileHash (Join-Path $p $rel) -Algorithm SHA256).Hash.ToLower() -ne $h) { throw 'hash mismatch' }
    & (Join-Path $root 'Build-DatabasePackage.ps1') -Version 9.9.9-test -OutputRoot $o -IncludeDevSeed *>$null
    if (-not (Test-Path (Join-Path $p 'db\10_Sample_Data_DEV_ONLY.sql'))) { throw 'opt-in dev seed missing' }
    # the packaged scripts run from the package folder in dry-run
    $out = & (Join-Path $p 'Deploy-Database.ps1') -Mode Upgrade -Environment Lab @d -SkipBackup *>&1 | ForEach-Object { "$_" }
    if (@(Files $out).Count -lt 20) { throw 'packaged deploy did not find its scripts' }
}
Remove-Item -LiteralPath $tmp -Recurse -Force -ErrorAction SilentlyContinue
if ($fail) { Write-Host "$fail test(s) failed" -ForegroundColor Red; exit 1 } else { Write-Host 'All passed' }
