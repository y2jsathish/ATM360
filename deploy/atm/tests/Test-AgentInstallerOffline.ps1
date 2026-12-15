#Requires -Version 5.1
<#
Offline tests for the installer remediation: path and msiexec argument handling, exit codes, the shared configuration rules (and their agreement with the Agent's C# enums), the
lab templates, level 2 hardware health from heartbeat samples, the preflight (with a fake Agent), signing tooling plans, and rules the scripts must keep (no execution-policy
changes, no unblocking). Needs no admin rights and installs nothing. Run: powershell -NoProfile -File Test-AgentInstallerOffline.ps1
#>
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$repoRoot = (Resolve-Path (Join-Path $root '..\..')).Path
$fail = 0
$onWindows = ($env:OS -eq 'Windows_NT')
function Test([string]$Name, [scriptblock]$Body) { try { & $Body; Write-Host "PASS  $Name" } catch { $script:fail++; Write-Host "FAIL  $Name : $($_.Exception.Message)" -ForegroundColor Red } }
function Throws([scriptblock]$Body, [string]$Like) { try { & $Body *>$null } catch { if ($_.Exception.Message -like $Like) { return } else { throw "threw a different error: $($_.Exception.Message)" } }; throw 'did not throw' }
function Status($res, $id) { $x = @($res | Where-Object Id -eq $id | Select-Object -First 1); if ($x.Count -and $x[0]) { $x[0].Status } else { $null } }
function Statuses($res, $id) { @($res | Where-Object Id -eq $id | ForEach-Object { $_.Status }) }
. (Join-Path $root '_AgentOnlyCommon.ps1')
$tmp = Join-Path ([IO.Path]::GetTempPath()) ("atm360-offline-" + [guid]::NewGuid().ToString('N')); New-Item -ItemType Directory $tmp | Out-Null
function Tpl([string]$name) { Get-Content -LiteralPath (Join-Path $root "config\appsettings.$name.json") -Raw }
function TplEdit([string]$name, [scriptblock]$Change) { $c = Tpl $name | ConvertFrom-Json; & $Change $c; $c | ConvertTo-Json -Depth 10 }

# ---------------- paths, msiexec arguments, exit codes ----------------
Test 'Paths: relative resolves against the PowerShell location; spaces survive; bad input is refused' {
    $d = Join-Path $tmp 'rel dir'; New-Item -ItemType Directory $d -Force | Out-Null
    Push-Location $d
    try {
        if ((Resolve-AbsolutePath './x y.msi') -ne (Join-Path $d 'x y.msi')) { throw 'relative path resolved elsewhere' }
        if ((Resolve-AbsolutePath "`"$(Join-Path $d 'a.msi')`"") -ne (Join-Path $d 'a.msi')) { throw 'quoted path not unquoted' }
        if (-not [IO.Path]::IsPathRooted((Resolve-AbsolutePath 'a.msi'))) { throw 'not rooted' }
        Throws { Resolve-AbsolutePath '' } '*empty*'
        if ($onWindows) { Throws { Resolve-AbsolutePath 'a|b.msi' } '*invalid character*' }
    } finally { Pop-Location }
}
Test 'msiexec arguments: safe quoting, and a value can never add arguments' {
    if ((ConvertTo-MsiArgument 'C:\a b\x.msi') -ne '"C:\a b\x.msi"') { throw 'spaces not quoted' }
    if ((ConvertTo-MsiArgument 'C:\Program Files (x86)\x.msi') -ne '"C:\Program Files (x86)\x.msi"') { throw 'parentheses not quoted' }
    if ((ConvertTo-MsiArgument 'C:\a\x.msi') -ne 'C:\a\x.msi') { throw 'plain path was changed' }
    if ((ConvertTo-MsiArgument 'C:\a b\') -ne '"C:\a b\\"') { throw 'trailing backslash not protected' }
    if ((ConvertTo-MsiArgument '{6A9E7B1E-0B6D-4C57-9D2F-1C1D5C0A5B11}') -ne '{6A9E7B1E-0B6D-4C57-9D2F-1C1D5C0A5B11}') { throw 'product code changed' }
    Throws { ConvertTo-MsiArgument 'a.msi" /x {00000000-0000-0000-0000-000000000000}' } '*quote or control*'
    Throws { ConvertTo-MsiArgument "a.msi`r`n/x" } '*quote or control*'
}
Test 'Exit codes: 0 and 3010 succeed; 1619, 1620, 1618, 1638 explain themselves; unknown codes are reported' {
    foreach ($c in 0, 3010) { if (-not (Get-MsiExitCodeInfo $c).Success) { throw "$c not a success" } }
    if (-not (Get-MsiExitCodeInfo 3010).RebootRequired) { throw '3010 should say restart' }
    foreach ($c in 1601, 1603, 1618, 1619, 1620, 1638, 1925) { $i = Get-MsiExitCodeInfo $c; if ($i.Success -or -not $i.Name -or -not $i.Hint) { throw "$c lacks a name/hint or counts as success" } }
    if ((Get-MsiExitCodeInfo 1619).Meaning -notmatch 'could not be opened') { throw '1619 meaning wrong' }
    $u = Get-MsiExitCodeInfo 9999; if ($u.Success -or $u.Name -ne 'MSI_9999') { throw 'unknown code mishandled' }
}
Test 'MSI log diagnosis picks out the failing lines' {
    $log = Join-Path $tmp 'x.log'
    Set-Content $log @('Note: 1: 1324 2: . 3: 1', 'MSI (s) Info line', 'Error 1920. Service failed to start', 'Action ended 12:00:00: InstallFinalize. Return value 3.')
    $d = @(Get-MsiLogDiagnosis $log) -join "`n"
    foreach ($n in '1324', 'Error 1920', 'Return value 3') { if ($d -notmatch $n) { throw "diagnosis misses '$n': $d" } }
    if (@(Get-MsiLogDiagnosis (Join-Path $tmp 'nolog.log')).Count -ne 0) { throw 'a missing log should give nothing' }
}
Test 'Test-MsiPackage refuses a missing, tiny or non-MSI file with a reason' {
    if ((Test-MsiPackage -Path (Join-Path $tmp 'missing.msi')).Ok) { throw 'missing accepted' }
    $tiny = Join-Path $tmp 'tiny.msi'; Set-Content $tiny 'x'
    $t = Test-MsiPackage -Path $tiny; if ($t.Ok -or $t.Reason -notmatch 'bytes') { throw "tiny: $($t.Reason)" }
    $zeros = Join-Path $tmp 'zeros.msi'; [IO.File]::WriteAllBytes($zeros, (New-Object byte[] 10000))
    $t = Test-MsiPackage -Path $zeros; if ($t.Ok -or $t.Reason -notmatch 'signature') { throw "zeros: $($t.Reason)" }
}

# ---------------- shared configuration rules ----------------
Test 'The device class and vendor lists equal the C# enums (the mirror cannot drift)' {
    $src = Get-Content -LiteralPath (Join-Path $repoRoot 'src\Devices\ATM.Devices.Abstractions\Enums.cs') -Raw
    function Members($enum) {
        $m = [regex]::Match($src, "enum\s+$enum\s*\{(?<b>[^}]*)\}"); if (-not $m.Success) { throw "enum $enum not found" }
        @(($m.Groups['b'].Value -replace '//[^\r\n]*', '') -split ',' | ForEach-Object { ($_ -replace '//.*', '' -replace '=.*', '').Trim() } | Where-Object { $_ })
    }
    $cs = Members 'DeviceClass'; $ps = Get-AgentDeviceClasses
    if (($cs -join ',') -ne ($ps -join ',')) { throw "DeviceClass differs. C#: $($cs -join ',') PowerShell: $($ps -join ',')" }
    $cs = Members 'VendorType'; $ps = Get-AgentVendorNames
    if (($cs -join ',') -ne ($ps -join ',')) { throw "VendorType differs. C#: $($cs -join ',') PowerShell: $($ps -join ',')" }
}
Test 'The DN-LAB template passes every rule, with the DN200V logical names' {
    $res = Test-AgentOnlyConfiguration -Json (Tpl 'DN-LAB')
    $bad = @($res | Where-Object Status -eq 'FAIL'); if ($bad) { throw "DN-LAB fails: $(($bad | ForEach-Object { "$($_.Id) $($_.Detail)" }) -join '; ')" }
    $c = Tpl 'DN-LAB' | ConvertFrom-Json
    $want = [ordered]@{ 'DN200V-LAB01-IDC' = 'CardReader|DN_SecDipCardRdr'; 'DN200V-LAB01-CDM' = 'CashDispenser|DN_CdmRm4V'; 'DN200V-LAB01-CIM' = 'CashAcceptor|DN_CimRm4V'; 'DN200V-LAB01-PTR' = 'ReceiptPrinter|DN_PtrRcpt'; 'DN200V-LAB01-SIU' = 'Siu|DN_SystemCtrlInt' }
    foreach ($k in $want.Keys) { $d = @($c.Monitoring.Devices | Where-Object DeviceId -eq $k); if ($d.Count -ne 1 -or ("$($d[0].DeviceClass)|$($d[0].LogicalName)") -ne $want[$k]) { throw "device $k is not '$($want[$k])'" } }
}
Test 'The classes the old dry run accepted (CashInModule, Printer, SensorsAndIndicators) are rejected before installation' {
    foreach ($bad in 'CashInModule', 'Printer', 'SensorsAndIndicators') {
        $j = TplEdit 'DN-LAB' ([scriptblock]::Create("param(`$c) `$c.Monitoring.Devices[4].DeviceClass = '$bad'"))
        $res = Test-AgentOnlyConfiguration -Json $j
        if ((Status $res 'AGT-007') -ne 'FAIL') { throw "$bad was not rejected" }
        if (($res | Where-Object Id -eq 'AGT-007').Detail -notmatch 'CardReader, CashDispenser, CashRecycler, ReceiptPrinter, PinPad, Siu, Other, CashAcceptor') { throw 'the message does not list the valid classes' }
    }
}
Test 'Each remaining schema rule rejects its defect, with an actionable message' {
    $cases = [ordered]@{
        'AGT-001 empty AgentId'   = @('AGT-001', { param($c) $c.Agent.AgentId = '' })
        'AGT-006 no LogicalName'  = @('AGT-006', { param($c) $c.Monitoring.Devices[3].LogicalName = '' })
        'AGT-008 duplicate id'    = @('AGT-008', { param($c) $c.Monitoring.Devices[4].DeviceId = $c.Monitoring.Devices[0].DeviceId })
        'AGT-009 AtmId mismatch'  = @('AGT-009', { param($c) $c.Monitoring.Devices[2].AtmId = 'SOMEONE-ELSE' })
        'AGT-010 bad interval'    = @('AGT-010', { param($c) $c.Monitoring.DefaultPollInterval = 'often' })
        'AGT-010 zero interval'   = @('AGT-010', { param($c) $c.Monitoring.DefaultPollInterval = '00:00:00' })
        'AGT-012 unknown vendor'  = @('AGT-012', { param($c) $c.Monitoring.Devices[0].Vendor = 'Wincor' })
    }
    foreach ($k in $cases.Keys) {
        $id, $change = $cases[$k]
        $res = Test-AgentOnlyConfiguration -Json (TplEdit 'DN-LAB' $change)
        if ((Status $res $id) -ne 'FAIL') { throw "$k not rejected" }
        if (-not ($res | Where-Object Id -eq $id).Detail) { throw "$k has no message" }
    }
    $none = TplEdit 'DN-LAB' { param($c) $c.Monitoring.Devices = @() }
    if ((Status (Test-AgentOnlyConfiguration -Json $none) 'AGT-005') -ne 'FAIL') { throw 'a site file with no devices was accepted' }
}
Test '-PolicyOnly leaves the schema to the Agent: schema rules are not evaluated, policy rules still are' {
    $j = TplEdit 'DN-LAB' { param($c) $c.Monitoring.Devices[4].DeviceClass = 'CashInModule'; $c.Agent.AgentId = '' }
    $res = Test-AgentOnlyConfiguration -Json $j -PolicyOnly
    if (Status $res 'AGT-007') { throw 'a schema rule ran in policy-only mode' }
    if ((Status $res 'AGT-001') -ne 'FAIL') { throw 'a policy rule did not run' }
}

# ---------------- lab templates ----------------
Test 'All six lab templates: valid JSON, transport and remote operations off, no secrets, supported classes and vendors' {
    foreach ($n in 'DN-LAB', 'NCR-LAB', 'HYOSUNG-LAB', 'GRG-LAB', 'OKI-LAB', 'GENERIC-LAB') {
        $j = Tpl $n; $c = $j | ConvertFrom-Json
        if ($c.Transport.Enabled -ne $false) { throw "$n transport not off" }
        if ($c.RemoteOperations.Agent.Enabled -ne $false -or $c.RemoteOperations.Agent.SelfHealing.Enabled -ne $false) { throw "$n remote operations not off" }
        if ($j -match '(?i)"[^"]*(password|secret|token|apikey|connectionstring|privatekey|thumbprint)[^"]*"\s*:') { throw "$n carries a secret-like key" }
        $res = Test-AgentOnlyConfiguration -Json $j
        foreach ($id in 'AGT-007', 'AGT-008', 'AGT-009', 'AGT-010', 'AGT-012', 'AGT-004') { if ((Status $res $id) -ne 'PASS') { throw "$n fails $id : $(($res | Where-Object Id -eq $id).Detail)" } }
        if ($c._Template.Name -ne $n) { throw "$n has the wrong template name" }
    }
}
Test 'Only DN-LAB is installable as shipped; every other vendor template needs field discovery and says so' {
    if (@(Test-AgentOnlyConfiguration -Json (Tpl 'DN-LAB') | Where-Object Status -eq 'FAIL').Count -ne 0) { throw 'DN-LAB should be installable' }
    foreach ($n in 'NCR-LAB', 'HYOSUNG-LAB', 'GRG-LAB', 'OKI-LAB', 'GENERIC-LAB') {
        $j = Tpl $n; $c = $j | ConvertFrom-Json
        if ((Status (Test-AgentOnlyConfiguration -Json $j) 'AGT-011') -ne 'FAIL') { throw "$n is installable with unverified logical names" }
        if ($c._Template.EvidenceStatus -notmatch '^UNVERIFIED') { throw "$n does not say it is unverified" }
        if ($j -match 'DN_') { throw "$n contains a Diebold Nixdorf logical name" }
        foreach ($d in $c.Monitoring.Devices) { if ($d.LogicalName -notmatch '^<FIELD-DISCOVERY') { throw "$n device $($d.DeviceId) has an invented logical name '$($d.LogicalName)'" } }
    }
    $v = @{ 'NCR-LAB' = 'NCR'; 'HYOSUNG-LAB' = 'Hyosung'; 'GRG-LAB' = 'GRG'; 'OKI-LAB' = 'OKI'; 'GENERIC-LAB' = 'GenericXfs'; 'DN-LAB' = 'DieboldNixdorf' }
    foreach ($k in $v.Keys) { $c = Tpl $k | ConvertFrom-Json; if (@($c.Monitoring.Devices | Where-Object { $_.Vendor -ne $v[$k] }).Count) { throw "$k has a device with a vendor other than $($v[$k])" } }
}
Test 'Templates select behaviour through the vendor profile, not through hard-coded paths' {
    $c = Tpl 'DN-LAB' | ConvertFrom-Json
    if ($c.Xfs.VendorOverride -ne 'DN') { throw 'DN-LAB should name the DN profile' }
    if ($c.Xfs.DiscoveryMode -ne 'Auto') { throw 'DN-LAB should search (Auto), not pin one DLL' }
    if ($c.Xfs.PSObject.Properties['AdditionalDllPaths']) { throw 'the DLL list is left to the Agent defaults, which stay configurable' }
}

# ---------------- level 2 hardware health ----------------
function Heartbeat($now, $diag, $events) {
    $h = [ordered]@{ AgentId = 'T'; State = 'Running'; UpdatedUtc = $now.ToString('o'); Health = 'Unknown'; Events = $events; Diagnostics = $diag }
    $p = Join-Path $tmp ("hb-" + [guid]::NewGuid().ToString('N') + '.json'); ($h | ConvertTo-Json -Depth 6) | Set-Content -LiteralPath $p; $p
}
$nowUtc = [datetime]::UtcNow
$evOk = @{ ProcessorRunning = $true; DurableJournal = $true }
Test 'Level 2 right after start: everything the Agent has not proved is UNKNOWN, never PASS' {
    $d = @{ AgentRunning = $true; XfsManagerConnected = $false; ConfiguredDevices = 5; ConnectedDevices = 0; PendingDevices = 5; FailedDevices = 0; FailedDeviceIds = @(); LastSuccessfulStatusRead = $null
            RegisteredEventSubscriptions = 0; LastEventReceived = $null; HealthStatus = 'Unknown'; HealthReason = 'The first health evaluation has not completed yet'; MonitoringLevel = 'Starting' }
    $res = Test-AgentHardwareHealth -HeartbeatPath (Heartbeat $nowUtc $d $evOk) -Now $nowUtc
    foreach ($id in 'HW-001', 'HW-002', 'HW-003', 'HW-004', 'HW-005', 'HW-007') { if ((Status $res $id) -ne 'UNKNOWN') { throw "$id is $(Status $res $id), expected UNKNOWN" } }
    if (@($res | Where-Object Status -eq 'PASS' | Where-Object Id -ne 'HW-006').Count -ne 0) { throw 'something passed without evidence' }
}
Test 'Level 2 with all devices connected and healthy: PASS' {
    $d = @{ AgentRunning = $true; XfsManagerConnected = $true; ConfiguredDevices = 5; ConnectedDevices = 5; PendingDevices = 0; FailedDevices = 0; FailedDeviceIds = @(); LastSuccessfulStatusRead = $nowUtc.AddSeconds(-4).ToString('o')
            RegisteredEventSubscriptions = 5; LastEventReceived = $nowUtc.AddSeconds(-30).ToString('o'); HealthStatus = 'Healthy'; HealthReason = 'All health checks passed.'; MonitoringLevel = 'Operational' }
    $res = Test-AgentHardwareHealth -HeartbeatPath (Heartbeat $nowUtc $d $evOk) -Now $nowUtc
    $notPass = @($res | Where-Object Status -ne 'PASS'); if ($notPass) { throw "not PASS: $(($notPass | ForEach-Object { "$($_.Id)=$($_.Status)" }) -join ', ')" }
}
Test 'Level 2 with nothing reachable: FAIL with the failed devices named' {
    $d = @{ AgentRunning = $true; XfsManagerConnected = $false; ConfiguredDevices = 2; ConnectedDevices = 0; PendingDevices = 0; FailedDevices = 2; FailedDeviceIds = @('A', 'B'); LastSuccessfulStatusRead = $null
            RegisteredEventSubscriptions = 0; LastEventReceived = $null; HealthStatus = 'Unhealthy'; HealthReason = 'Devices: No device can be read.'; MonitoringLevel = 'Failed' }
    $res = Test-AgentHardwareHealth -HeartbeatPath (Heartbeat $nowUtc $d $evOk) -Now $nowUtc
    foreach ($id in 'HW-001', 'HW-002', 'HW-003', 'HW-007') { if ((Status $res $id) -ne 'FAIL') { throw "$id is $(Status $res $id), expected FAIL" } }
    if (($res | Where-Object Id -eq 'HW-002').Detail -notmatch 'A, B') { throw 'failed devices not named' }
}
Test 'Level 2 partial: WARN, and a heartbeat without Diagnostics or an old heartbeat is UNKNOWN, not PASS' {
    $d = @{ AgentRunning = $true; XfsManagerConnected = $true; ConfiguredDevices = 5; ConnectedDevices = 4; PendingDevices = 0; FailedDevices = 1; FailedDeviceIds = @('SIU'); LastSuccessfulStatusRead = $nowUtc.AddSeconds(-4).ToString('o')
            RegisteredEventSubscriptions = 4; LastEventReceived = $null; HealthStatus = 'Degraded'; HealthReason = 'Devices: 1 of 5 devices cannot be read'; MonitoringLevel = 'Partial' }
    $res = Test-AgentHardwareHealth -HeartbeatPath (Heartbeat $nowUtc $d $evOk) -Now $nowUtc
    if ((Status $res 'HW-002') -ne 'WARN' -or (Status $res 'HW-007') -ne 'WARN') { throw 'partial should WARN' }
    $res = Test-AgentHardwareHealth -HeartbeatPath (Heartbeat $nowUtc $null $evOk) -Now $nowUtc
    if ((Status $res 'HW-000') -ne 'UNKNOWN') { throw 'missing Diagnostics should be UNKNOWN' }
    $res = Test-AgentHardwareHealth -HeartbeatPath (Heartbeat $nowUtc.AddMinutes(-10) $d $evOk) -Now $nowUtc
    if ((Status $res 'HW-000') -ne 'UNKNOWN') { throw 'a stale heartbeat should be UNKNOWN' }
    if ((Status (Test-AgentHardwareHealth -HeartbeatPath (Join-Path $tmp 'none.json') -Now $nowUtc) 'HW-000') -ne 'UNKNOWN') { throw 'no heartbeat should be UNKNOWN' }
}

# ---------------- preflight: the Agent is the authority ----------------
# A stand-in for ATM360.Agent.exe: prints the given lines and exits with the given code (a .cmd file on Windows, a shell script elsewhere).
function New-FakeAgent([string]$Name, [int]$Code, [string[]]$Lines) {
    if ($onWindows) { $p = Join-Path $tmp "$Name.cmd"; Set-Content $p (@('@echo off') + @($Lines | ForEach-Object { "echo $_" }) + @("exit /b $Code")) }
    else { $p = Join-Path $tmp "$Name.sh"; Set-Content $p (@('#!/bin/sh') + @($Lines | ForEach-Object { "echo '$_'" }) + @("exit $Code")); & chmod +x $p }
    $p
}
Test 'Preflight with the Agent: its verdict decides the schema; policy rules still apply; the mirror is not used' {
    $dn = Join-Path $tmp 'DN.json'; Set-Content $dn (Tpl 'DN-LAB')
    $ok = New-FakeAgent 'agent-ok' 0 @('Configuration is valid.')
    $res = Test-AgentOnlyPreflight -ConfigPath $dn -AgentExe $ok -ScratchRoot (Join-Path $tmp 'pf1')
    if ((Status $res 'AGENT-CFG') -ne 'PASS') { throw 'a valid verdict was not reported' }
    if (Status $res 'AGT-007') { throw 'the mirror ran although the Agent answered' }
    if ((Status $res 'AGT-001') -ne 'PASS') { throw 'policy rules did not run' }
    $no = New-FakeAgent 'agent-no' 78 @('  - Monitoring:Devices:4: DeviceClass CashInModule is not one of CardReader, Other.', '  - Agent:DataDirectory is not writable.')
    $res = Test-AgentOnlyPreflight -ConfigPath $dn -AgentExe $no -ScratchRoot (Join-Path $tmp 'pf2')
    $f = @($res | Where-Object { $_.Id -eq 'AGENT-CFG' -and $_.Status -eq 'FAIL' }); if ($f.Count -ne 2) { throw "expected two Agent problems, got $($f.Count)" }
    if ($f[0].Detail -notmatch "CashInModule") { throw 'the Agent message was not passed on' }
}
Test 'Preflight falls back to the mirror only loudly, when the Agent cannot give a verdict' {
    $dn = Join-Path $tmp 'DN2.json'; Set-Content $dn (TplEdit 'DN-LAB' { param($c) $c.Monitoring.Devices[4].DeviceClass = 'CashInModule' })
    $crash = New-FakeAgent 'agent-crash' 1 @('boom')
    $res = Test-AgentOnlyPreflight -ConfigPath $dn -AgentExe $crash -ScratchRoot (Join-Path $tmp 'pf3')
    if ((Status $res 'AGENT-CFG') -ne 'WARN') { throw 'a crashing validator must be a warning' }
    if ((Status $res 'AGENT-SRC') -ne 'WARN') { throw 'using the mirror must be announced' }
    if ((Status $res 'AGT-007') -ne 'FAIL') { throw 'the mirror did not reject CashInModule' }
    $missing = Test-AgentOnlyPreflight -ConfigPath (Join-Path $tmp 'nope.json') -ScratchRoot (Join-Path $tmp 'pf4')
    if ((Status $missing 'CFG-000') -ne 'FAIL') { throw 'a missing configuration was not refused' }
}

# ---------------- install / rollback / build dry runs and rules the scripts must keep ----------------
Test 'Install dry run: relative MSI and config paths are shown as absolute paths' {
    $d = Join-Path $tmp 'cwd dir'; New-Item -ItemType Directory $d -Force | Out-Null
    Set-Content (Join-Path $d 'site.json') (Tpl 'DN-LAB')
    Push-Location $d
    try { $out = (& (Join-Path $root 'Install-Atm360AgentOnly.ps1') -MsiPath './ATM360 agent.msi' -ConfigPath './site.json' -DataDirectory (Join-Path $tmp 'dd') -DryRun *>&1 | ForEach-Object { "$_" }) -join "`n" } finally { Pop-Location }
    if ($out -notmatch [regex]::Escape((Join-Path $d 'ATM360 agent.msi'))) { throw "the MSI path was not made absolute:`n$out" }
    if ($out -notmatch [regex]::Escape((Join-Path $d 'site.json'))) { throw 'the config path was not made absolute' }
}
Test 'Install: a configuration the Agent would reject fails in PREFLIGHT, before anything is installed' {
    $bad = Join-Path $tmp 'bad-class.json'; Set-Content $bad (TplEdit 'DN-LAB' { param($c) $c.Monitoring.Devices[0].DeviceClass = 'SensorsAndIndicators' })
    Throws { & (Join-Path $root 'Install-Atm360AgentOnly.ps1') -MsiPath a.msi -ConfigPath $bad -DataDirectory (Join-Path $tmp 'dd2') -DryRun } '*PREFLIGHT*'
    if (Test-Path (Join-Path $tmp 'dd2')) { throw 'a rejected configuration created the data directory' }
}
Test 'Rollback dry run names the artifact check and the stale-service cleanup' {
    $none = (& (Join-Path $root 'Rollback-Atm360AgentOnly.ps1') -DataDirectory (Join-Path $tmp 'nodata2') -DryRun *>&1 | ForEach-Object { "$_" }) -join "`n"
    if ($none -notmatch 'leftover service registration') { throw 'first-install cleanup not planned' }
    $d = Join-Path $tmp 'withstate2'; New-Item -ItemType Directory (Join-Path $d 'rollback') -Force | Out-Null
    Set-Content (Join-Path $d 'rollback\agent-only-state.json') '{"previousVersion":"1.0.0","previousMsi":"C:\\x\\a.msi","configBackup":"C:\\x\\c.json"}'
    $with = (& (Join-Path $root 'Rollback-Atm360AgentOnly.ps1') -DataDirectory $d -DryRun *>&1 | ForEach-Object { "$_" }) -join "`n"
    if ($with -notmatch 'check the previous MSI first') { throw 'the artifact check is not planned' }
}
Test 'Signing: the build plan signs before hashing and can refuse unsigned scripts; the signer never takes a password argument' {
    $out = (& (Join-Path $root 'Build-AgentOnlyPackage.ps1') -Version 2.0.0 -OutputRoot (Join-Path $tmp 'out2') -SignScripts -CertificateThumbprint ABCDEF -RequireSignedScripts -DryRun *>&1 | ForEach-Object { "$_" }) -join "`n"
    $iSign = $out.IndexOf('Authenticode-sign'); $iVerify = $out.IndexOf('verify that every staged script'); $iHash = $out.IndexOf('SHA256SUMS.txt')
    if ($iSign -lt 0 -or $iVerify -lt 0 -or $iHash -lt 0) { throw "plan lacks a step:`n$out" }
    if (-not ($iSign -lt $iVerify -and $iVerify -lt $iHash)) { throw 'order must be sign, verify, hash' }
    $sig = Get-Content (Join-Path $root 'Sign-AgentOnlyScripts.ps1') -Raw
    if ($sig -match '\[string\]\$(Pfx)?Password\b') { throw 'the signer accepts a password argument' }
    $o = (& (Join-Path $root 'Sign-AgentOnlyScripts.ps1') -Path $root -CertificateThumbprint ABC -DryRun *>&1 | ForEach-Object { "$_" }) -join "`n"
    if ($o -notmatch 'would sign' -or $o -notmatch '_AtmCommon\.ps1') { throw 'dry run did not list the scripts' }
}
Test 'Signature verification: unsigned scripts fail, an empty folder fails' {
    if (-not $onWindows) { return }
    $d = Join-Path $tmp 'unsigned'; New-Item -ItemType Directory $d | Out-Null; Set-Content (Join-Path $d 'a.ps1') 'Write-Host hi'
    & powershell -NoProfile -File (Join-Path $root 'Test-AgentOnlyScriptSignatures.ps1') -Path $d *>$null
    if ($LASTEXITCODE -eq 0) { throw 'an unsigned script passed' }
    $e = Join-Path $tmp 'emptyfolder'; New-Item -ItemType Directory $e | Out-Null
    & powershell -NoProfile -File (Join-Path $root 'Test-AgentOnlyScriptSignatures.ps1') -Path $e *>$null
    if ($LASTEXITCODE -eq 0) { throw 'an empty folder passed' }
}
Test 'The shipped scripts never change execution policy, unblock files or bypass signing; they are ASCII (a signature survives only ASCII or BOM files)' {
    $scripts = Get-ChildItem $root -Filter *.ps1 -File
    foreach ($f in $scripts) {
        $t = Get-Content -LiteralPath $f.FullName -Raw
        $code = ([regex]::Replace($t, '(?s)<#.*?#>', '') -split "`n" | Where-Object { $_ -notmatch '^\s*#' }) -join "`n"
        foreach ($pat in 'Set-ExecutionPolicy', 'Unblock-File', '-ExecutionPolicy\s+Bypass', 'Zone\.Identifier', 'Remove-Item[^\n]*:Zone') {
            if ($code -match $pat) { throw "$($f.Name) contains '$pat'" }
        }
        if ($t -match '[^\x00-\x7F]') { throw "$($f.Name) contains non-ASCII characters" }
    }
}
Test 'The MSI helpers pass arguments to msiexec only through the quoting function' {
    $t = Get-Content -LiteralPath (Join-Path $root '_AtmCommon.ps1') -Raw
    if ($t -notmatch 'ConvertTo-MsiArgument \$_') { throw 'Invoke-Msi does not quote every argument' }
    if ($t -notmatch '-WorkingDirectory \(\[Environment\]::SystemDirectory\)') { throw 'msiexec must not inherit an arbitrary working directory' }
}

Remove-Item $tmp -Recurse -Force -ErrorAction SilentlyContinue
if ($fail) { Write-Host "$fail test(s) failed." -ForegroundColor Red; exit 1 } else { Write-Host 'All installer offline tests passed.' }
