#Requires -Version 5.1
#Requires -RunAsAdministrator
<#
Windows installer tests: the real MSIs, the real scripts, the real Windows Installer and Service Control Manager, on a machine you can afford to change (a CI runner or a spare ATM).
It installs, upgrades, rolls back and uninstalls the ATM360 Agent several times. There is no XFS and no hardware on a CI runner, so these tests prove INSTALLATION behaviour (level 1) and
that the Agent reports, but does not claim, hardware health (level 2). They are not DN lab evidence.
  -MsiV1  the older MSI (for example 0.1.0-ci.N)      -MsiV2  the newer MSI      -ScriptsDir  the staged scripts folder of the package (it holds config\)
#>
param([Parameter(Mandatory)][string]$MsiV1, [Parameter(Mandatory)][string]$MsiV2, [Parameter(Mandatory)][string]$ScriptsDir, [string]$WorkRoot = (Join-Path ([IO.Path]::GetTempPath()) 'atm360-installer-tests'))
$ErrorActionPreference = 'Stop'
$ScriptsDir = (Resolve-Path $ScriptsDir).Path; $MsiV1 = (Resolve-Path $MsiV1).Path; $MsiV2 = (Resolve-Path $MsiV2).Path
. (Join-Path $ScriptsDir '_AgentOnlyCommon.ps1')
$dd = Join-Path $env:ProgramData 'ATM360'
$install = Join-Path $ScriptsDir 'Install-Atm360AgentOnly.ps1'
$rollback = Join-Path $ScriptsDir 'Rollback-Atm360AgentOnly.ps1'
$uninstall = Join-Path $ScriptsDir 'Uninstall-Atm360AgentOnly.ps1'
$verify = Join-Path $ScriptsDir 'Verify-Atm360AgentOnly.ps1'
$dnConfig = Join-Path $ScriptsDir 'config\appsettings.DN-LAB.json'
$fail = 0
New-Item -ItemType Directory -Force -Path $WorkRoot | Out-Null

function Test([string]$Name, [scriptblock]$Body) { try { & $Body; Write-Host "PASS  $Name" -ForegroundColor Green } catch { $script:fail++; Write-Host "FAIL  $Name : $($_.Exception.Message)" -ForegroundColor Red; Write-Host $_.ScriptStackTrace } }
function Expect-Throw([scriptblock]$Body, [string]$Like) {
    $msg = $null; try { & $Body *>&1 | Out-Null } catch { $msg = $_.Exception.Message }
    if (-not $msg) { throw 'it did not fail' }
    if ($msg -notlike $Like) { throw "it failed with a different message (wanted $Like): $msg" }
    $msg
}
function Version { $k = Get-ItemProperty 'HKLM:\SOFTWARE\WOW6432Node\ATM360\AgentOnly' -ErrorAction SilentlyContinue; if ($k) { $k.Version } else { $null } }
function Svc { Get-Service -Name ATM360Agent -ErrorAction SilentlyContinue }
function Assert([bool]$Condition, [string]$Message) { if (-not $Condition) { throw $Message } }
function Reset-Machine {
    if (Svc -or (Version)) { try { & $uninstall *>&1 | Out-Null } catch { Write-Host "      (uninstall during reset: $($_.Exception.Message))" } }
    if (Svc) { & sc.exe delete ATM360Agent | Out-Null; Start-Sleep 2 }
    foreach ($p in 'rollback', 'installers', 'appsettings.Local.json', 'heartbeat.json') { Remove-Item (Join-Path $dd $p) -Recurse -Force -ErrorAction SilentlyContinue }
}
function Level1Fails { @(& $verify -Quiet -PassThru | Where-Object { $_.Level -eq 1 -and $_.Status -eq 'FAIL' }) }

Reset-Machine

Test 'MSI validation: absolute and spaced paths give the package identity' {
    $spaced = Join-Path $WorkRoot 'a folder with spaces'; New-Item -ItemType Directory -Force -Path $spaced | Out-Null
    Copy-Item $MsiV1 $spaced
    foreach ($p in $MsiV1, (Join-Path $spaced (Split-Path $MsiV1 -Leaf))) {
        $t = Test-MsiPackage -Path $p
        Assert $t.Ok "not accepted: $($t.Reason)"
        Assert $t.DatabaseChecked 'the MSI was not opened as a Windows Installer database'
        Assert ($t.ProductName -eq 'ATM360 Agent' -and $t.ProductVersion -eq '0.1.0' -and $t.ProductCode -match '^\{') "identity wrong: $($t.ProductName) $($t.ProductVersion) $($t.ProductCode)"
    }
}
Test 'MSI validation: missing, not an MSI, corrupted header, unreadable' {
    Assert (-not (Test-MsiPackage -Path (Join-Path $WorkRoot 'nothing.msi')).Ok) 'a missing file was accepted'
    $text = Join-Path $WorkRoot 'text.msi'; Set-Content $text ('hello ' * 5000)
    $t = Test-MsiPackage -Path $text; Assert (-not $t.Ok -and $t.Reason -match 'signature') "a text file: $($t.Reason)"
    $bad = Join-Path $WorkRoot 'corrupt.msi'; Copy-Item $MsiV1 $bad -Force
    $fs = [IO.File]::Open($bad, 'Open', 'ReadWrite'); try { $fs.Position = 8; $fs.Write((New-Object byte[] 200), 0, 200) } finally { $fs.Dispose() }
    $t = Test-MsiPackage -Path $bad; Assert (-not $t.Ok) 'a corrupted MSI header was accepted'
    $locked = Join-Path $WorkRoot 'locked.msi'; Copy-Item $MsiV1 $locked -Force
    & icacls.exe $locked /deny "$($env:USERNAME):(R)" | Out-Null
    try { $t = Test-MsiPackage -Path $locked; if ($t.Ok) { Write-Host '      (the deny entry did not block this account: permission case not demonstrable here)' } else { Assert ($t.Reason -match 'cannot be read') "unreadable: $($t.Reason)" } }
    finally { & icacls.exe $locked /remove:d "$($env:USERNAME)" | Out-Null }
}
Test 'Invoke-Msi: a file that is not a package fails with the code name, the hint and the log; a missing file never reaches msiexec' {
    $text = Join-Path $WorkRoot 'text.msi'; $log = Join-Path $WorkRoot 'bad-install.log'
    $m = Expect-Throw { Invoke-Msi @('/i', $text) $log } '*msiexec failed: 16*'
    Assert ($m -match 'ERROR_INSTALL_PACKAGE_(OPEN_FAILED|INVALID)') "no code name: $m"
    Assert ($m -match 'Log: ') 'the log path is not reported'
    Assert (Test-Path $log) 'the verbose log was not kept'
    Expect-Throw { Invoke-Msi @('/i', '.\does-not-exist.msi') $log } '*MSI not found*' | Out-Null
}
Test 'Preflight uses the Agent from the MSI: CashInModule is rejected by the Agent itself, nothing installed' {
    $badCfg = Join-Path $WorkRoot 'cashin.json'
    $c = Get-Content $dnConfig -Raw | ConvertFrom-Json; $c.Monitoring.Devices[4].DeviceClass = 'CashInModule'; $c | ConvertTo-Json -Depth 10 | Set-Content $badCfg
    $res = Test-AgentOnlyPreflight -ConfigPath $badCfg -MsiPath $MsiV1
    Assert (-not (@($res | Where-Object Id -eq 'AGENT-SRC'))) 'the Agent could not be run, the mirror was used'
    $f = @($res | Where-Object { $_.Id -eq 'AGENT-CFG' -and $_.Status -eq 'FAIL' })
    Assert ($f.Count -ge 1 -and ($f.Detail -join ' ') -match 'CashInModule') "the Agent did not reject CashInModule: $($res | Out-String)"
    $m = Expect-Throw { & $install -MsiPath $MsiV1 -ConfigPath $badCfg } '*[[]PREFLIGHT]*'
    Assert (-not (Svc) -and -not (Version)) 'a rejected configuration left an installation behind'
    $good = Test-AgentOnlyPreflight -ConfigPath $dnConfig -MsiPath $MsiV1
    Assert (@($good | Where-Object Status -eq 'FAIL').Count -eq 0) "the DN200V configuration was rejected: $($good | Out-String)"
    Assert ((@($good | Where-Object Id -eq 'AGENT-CFG')[0]).Status -eq 'PASS') 'the Agent did not accept the DN200V configuration'
}
Test 'A tampered MSI is refused by its .sha256 before anything is installed' {
    $d = Join-Path $WorkRoot 'tamper'; New-Item -ItemType Directory -Force -Path $d | Out-Null
    $m = Join-Path $d (Split-Path $MsiV1 -Leaf); Copy-Item $MsiV1 $m -Force; Copy-Item "$MsiV1.sha256" "$m.sha256" -Force
    $fs = [IO.File]::Open($m, 'Open', 'ReadWrite'); try { $fs.Position = $fs.Length - 1; $b = $fs.ReadByte(); $fs.Position = $fs.Length - 1; $fs.WriteByte([byte](($b + 1) % 256)) } finally { $fs.Dispose() }
    Expect-Throw { & $install -MsiPath $m -ConfigPath $dnConfig } '*PREFLIGHT*' | Out-Null
    Assert (-not (Svc) -and -not (Version)) 'a tampered MSI was installed'
}

Test 'Fresh install: relative MSI path with spaces, from a different process directory; level 1 passes; hardware health is not claimed' {
    $pkg = Join-Path $WorkRoot 'fresh install dir'; New-Item -ItemType Directory -Force -Path $pkg | Out-Null
    Copy-Item $MsiV1 $pkg -Force; Copy-Item "$MsiV1.sha256" $pkg -Force
    $leaf = Split-Path $MsiV1 -Leaf
    Push-Location $pkg; $oldCwd = [Environment]::CurrentDirectory; [Environment]::CurrentDirectory = $env:SystemRoot
    try { & $install -MsiPath ".\$leaf" -ConfigPath $dnConfig -StartTimeoutSeconds 90 } finally { [Environment]::CurrentDirectory = $oldCwd; Pop-Location }
    Assert ((Version) -eq '0.1.0') "version is '$(Version)'"
    Assert ((Svc).Status -eq 'Running') 'the service is not running'
    Assert (@(Level1Fails).Count -eq 0) "level 1 fails: $((Level1Fails | ForEach-Object { $_.Id }) -join ', ')"
    $cim = Get-CimInstance Win32_Service -Filter "Name='ATM360Agent'"; Assert ($cim.StartName -eq 'LocalSystem') 'not LocalSystem'
    $l2 = @(& $verify -Quiet -PassThru | Where-Object Level -eq 2)
    Assert ($l2.Count -ge 5) 'level 2 was not reported'
    foreach ($id in 'HW-001', 'HW-002', 'HW-003') { Assert (($l2 | Where-Object Id -eq $id).Status -ne 'PASS') "$id passed on a machine with no XFS devices: hardware health was fabricated" }
    # devices register with the monitor one after another at start-up, and the heartbeat is refreshed every 30 s: wait until it shows all five
    $until = (Get-Date).AddSeconds(90)
    do { $hb = Get-Content (Join-Path $dd 'heartbeat.json') -Raw | ConvertFrom-Json; if ($hb.Diagnostics.ConfiguredDevices -eq 5) { break }; Start-Sleep -Seconds 5 } while ((Get-Date) -lt $until)
    Assert ($hb.Diagnostics.ConfiguredDevices -eq 5) "ConfiguredDevices is $($hb.Diagnostics.ConfiguredDevices)"
    Assert ($hb.Diagnostics.ConnectedDevices -eq 0) 'devices claimed to be connected without XFS'
    Assert ($hb.Diagnostics.HealthStatus -ne 'Healthy') "health is $($hb.Diagnostics.HealthStatus) with no hardware"
    Assert (-not [string]::IsNullOrWhiteSpace($hb.Diagnostics.HealthReason)) 'no health reason'
}
Test 'Upgrade whose health check fails is rolled back to the previous version and its configuration' {
    $cfgBefore = (Get-FileHash (Join-Path $dd 'appsettings.Local.json')).Hash
    $m = Expect-Throw { & $install -MsiPath $MsiV2 -ConfigPath $dnConfig -RehearseFailureAt HealthCheck } '*[[]HEALTH]*'
    Assert ($m -notmatch 'ROLLBACK FAILED') "the rollback failed: $m"
    Assert ((Version) -eq '0.1.0') "version is '$(Version)', expected 0.1.0 after rollback"
    Assert ((Svc).Status -eq 'Running') 'the service is not running after rollback'
    Assert ((Get-FileHash (Join-Path $dd 'appsettings.Local.json')).Hash -eq $cfgBefore) 'the previous configuration was not restored'
    Assert (@(Get-ChildItem (Join-Path $dd 'rollback') -Filter 'failed-appsettings.Local.*.json').Count -ge 1) 'the failed attempt''s configuration was not kept as evidence'
    Assert (@(Get-ChildItem (Join-Path $dd 'logs') -Filter 'agent-msi-install-*.log').Count -ge 2) 'MSI logs were not preserved'
    Assert (@(Level1Fails).Count -eq 0) 'level 1 fails after the rollback'
}
Test 'Upgrade succeeds with an absolute path and records the previous version' {
    & $install -MsiPath $MsiV2 -ConfigPath $dnConfig -StartTimeoutSeconds 90
    Assert ((Version) -eq '0.2.0') "version is '$(Version)'"
    $st = Get-Content (Join-Path $dd 'rollback\agent-only-state.json') -Raw | ConvertFrom-Json
    Assert ($st.previousVersion -eq '0.1.0' -and (Test-Path $st.previousMsi)) 'the rollback state is incomplete'
}
Test 'Rollback without its artifacts refuses and leaves the current version installed' {
    $keep = Join-Path $dd 'installers\0.1.0'; $hold = Join-Path $WorkRoot 'held-installers'
    Move-Item $keep $hold -Force
    try {
        $m = Expect-Throw { & $rollback -Automatic } '*ROLLBACK NOT POSSIBLE*'
        Assert ((Version) -eq '0.2.0' -and (Svc)) 'the current version was disturbed by a rollback that could not run'
    } finally { Move-Item $hold $keep -Force }
}
Test 'Explicit rollback restores the previous version' {
    & $rollback -Automatic
    Assert ((Version) -eq '0.1.0') "version is '$(Version)'"
    Assert ((Svc).Status -eq 'Running') 'the service is not running after rollback'
    Assert (@(Level1Fails).Count -eq 0) 'level 1 fails after the rollback'
}
Test 'Downgrade is refused in PREFLIGHT with a named reason, and nothing changes' {
    & $install -MsiPath $MsiV2 -ConfigPath $dnConfig -StartTimeoutSeconds 90
    $m = Expect-Throw { & $install -MsiPath $MsiV1 -ConfigPath $dnConfig -StartTimeoutSeconds 60 } '*[[]PREFLIGHT]*'
    Assert ($m -match 'newer version|downgrade') "the downgrade refusal is not explained: $m"
    Assert ((Version) -eq '0.2.0' -and (Svc).Status -eq 'Running') 'the installed version changed after a refused downgrade'
}
Test 'Failed FIRST install: service start fails, everything is removed, the failed configuration is kept as evidence' {
    Reset-Machine
    $m = Expect-Throw { & $install -MsiPath $MsiV1 -ConfigPath $dnConfig -RehearseFailureAt ServiceStart } '*[[]SERVICE]*'
    Assert ($m -notmatch 'ROLLBACK FAILED') "the rollback failed: $m"
    Assert (-not (Svc)) 'a stale service registration is left'
    Assert (-not (Version)) 'the product is still registered'
    Assert (-not (Test-Path (Join-Path $dd 'appsettings.Local.json'))) 'the failed attempt''s configuration is still active'
    Assert (@(Get-ChildItem (Join-Path $dd 'rollback') -Filter 'failed-appsettings.Local.*.json' -ErrorAction SilentlyContinue).Count -ge 1) 'the failed configuration was not kept'
    Assert (@(Get-ChildItem (Join-Path $dd 'logs') -Filter 'agent-msi-*.log').Count -ge 2) 'the install and uninstall logs were not kept'
}
Test 'Failed first install after the MSI step (MSI ok, later stage fails) leaves nothing behind either' {
    Reset-Machine
    Expect-Throw { & $install -MsiPath $MsiV1 -ConfigPath $dnConfig -RehearseFailureAt AfterMsiInstall } '*Rehearsed failure*' | Out-Null
    Assert (-not (Svc) -and -not (Version)) 'the product or service is left behind'
}
Test 'Uninstall removes the service and keeps the data' {
    Reset-Machine
    & $install -MsiPath $MsiV1 -ConfigPath $dnConfig -StartTimeoutSeconds 90
    & $uninstall
    Assert (-not (Svc) -and -not (Version)) 'still installed'
    Assert (Test-Path $dd) 'the data folder was removed'
}

Reset-Machine
Remove-Item $WorkRoot -Recurse -Force -ErrorAction SilentlyContinue
if ($fail) { Write-Host "$fail installer test(s) failed." -ForegroundColor Red; exit 1 } else { Write-Host 'All installer tests passed.' }
