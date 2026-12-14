# Shared, testable helpers for the Agent-only production package. Dot-source: . "$PSScriptRoot\_AgentOnlyCommon.ps1" (it loads _AtmCommon.ps1 as well).
Set-StrictMode -Version Latest
. (Join-Path $PSScriptRoot '_AtmCommon.ps1')

# Product, folders and file names the Agent-only package must and must not contain. One list, used by the build, the verifier and the tests.
$script:AgentOnlyExcluded = @('XfsExplorer', 'VendorCertification', 'vendor-lab', 'Simulator', 'XfsSimulator')

function Get-AgentOnlyExcluded { $script:AgentOnlyExcluded }

function Get-InstalledAgentOnlyVersion {
    $k = Get-ItemProperty -Path 'HKLM:\SOFTWARE\WOW6432Node\ATM360\AgentOnly' -ErrorAction SilentlyContinue
    if (-not $k) { $k = Get-ItemProperty -Path 'HKLM:\SOFTWARE\ATM360\AgentOnly' -ErrorAction SilentlyContinue }
    if ($k) { $k.Version } else { $null }
}

# Evaluates a production site configuration. FAIL means the Agent must not be started with it. Unlike the lab guard, remote operations may be on (a production
# site decides that), but then HTTPS and a client certificate are mandatory, because commands arrive over that channel.
# Two groups of rules:
#   POLICY (always): AGT-001..004, 011. What a production site must satisfy that the Agent itself does not enforce (an explicit AgentId, no secrets, HTTPS and a client
#   certificate when the transport is on, no unfilled template placeholders).
#   SCHEMA (skipped with -PolicyOnly): AGT-005..010, 012. A mirror of what ATM360.Agent.exe --validate-config enforces. When the Agent's validator runs, it is the authority and
#   only the POLICY group is evaluated here, so the two can never disagree about the schema.
function Test-AgentOnlyConfiguration {
    param([Parameter(Mandatory)][string]$Json, [string]$DefaultsJson = '{}', [switch]$PolicyOnly)
    $r = New-Object System.Collections.Generic.List[object]
    function Add($id, $status, $detail) { $r.Add([pscustomobject]@{ Id = $id; Status = $status; Detail = $detail }) }
    try { $cfg = $Json | ConvertFrom-Json; $def = $DefaultsJson | ConvertFrom-Json } catch { Add 'AGT-PARSE' 'FAIL' "Configuration is not valid JSON: $($_.Exception.Message)"; return $r }
    if ($null -eq $cfg) { Add 'AGT-PARSE' 'FAIL' 'Configuration is empty.'; return $r }
    function Get-Path($o, [string[]]$path) { foreach ($p in $path) { if ($null -eq $o -or $null -eq $o.PSObject.Properties[$p]) { return $null }; $o = $o.PSObject.Properties[$p].Value }; $o }
    function Effective($path) { $v = Get-Path $cfg $path; if ($null -ne $v) { $v } else { Get-Path $def $path } }

    $agentId = Effective @('Agent', 'AgentId')
    Add 'AGT-001' $(if ($agentId -match '^[A-Za-z0-9_-]{1,32}$') { 'PASS' } else { 'FAIL' }) "Agent:AgentId is set explicitly (1-32 letters, digits, '-' or '_'): '$agentId'."
    $te = Effective @('Transport', 'Enabled'); $ro = Effective @('RemoteOperations', 'Agent', 'Enabled')
    if ($te -eq $true) {
        $url = Effective @('Transport', 'ServerUrl'); $thumb = Effective @('Transport', 'CertificateThumbprint')
        Add 'AGT-002' $(if ($url -match '^https://') { 'PASS' } else { 'FAIL' }) "Server URL uses HTTPS ('$url')."
        Add 'AGT-003' $(if ($thumb -match '^[0-9A-Fa-f]{40}$') { 'PASS' } else { 'FAIL' }) 'A client certificate thumbprint (40 hex characters) is configured: certificate authentication, no shared secret.'
    }
    else {
        Add 'AGT-002' $(if ($ro -eq $true) { 'FAIL' } else { 'WARN' }) $(if ($ro -eq $true) { 'Remote operations are on but the transport is off: commands cannot arrive.' } else { 'Transport is off: events stay on the ATM only.' })
    }
    $secretKeys = [regex]::Matches($Json, '"(?<k>[^"]*(password|secret|token|apikey|connectionstring|privatekey)[^"]*)"\s*:', 'IgnoreCase') | ForEach-Object { $_.Groups['k'].Value }
    Add 'AGT-004' $(if ($secretKeys) { 'FAIL' } else { 'PASS' }) $(if ($secretKeys) { "Secret-like keys in the configuration: $($secretKeys -join ', '). Configuration files must hold no secrets." } else { 'No secret-like keys in the configuration.' })
    $devs = @(@(Effective @('Monitoring', 'Devices')) | Where-Object { $_ })
    $holes = @($devs | Where-Object { ([string](Get-Path $_ @('LogicalName'))) -match '^\s*<' })
    Add 'AGT-011' $(if ($holes.Count -eq 0) { 'PASS' } else { 'FAIL' }) $(if ($holes.Count) { "$($holes.Count) device(s) still hold a template placeholder as LogicalName. Run ATM360.Agent.exe --discover-devices on the ATM and use the names it finds." } else { 'No unfilled template placeholders.' })
    if ($PolicyOnly) { return $r }

    Add 'AGT-005' $(if ($devs.Count -gt 0) { 'PASS' } else { 'FAIL' }) "$($devs.Count) monitored device(s) configured. A site file with none monitors nothing (use ATM360.Agent.exe --discover-devices to list the logical names)."
    $classes = Get-AgentDeviceClasses; $vendors = Get-AgentVendorNames
    $seen = @{}; $dup = @(); $noId = 0; $noName = 0; $badClass = @(); $badVendor = @(); $badAtm = @()
    foreach ($d in $devs) {
        $id = [string](Get-Path $d @('DeviceId'))
        if (-not $id.Trim()) { $noId++ } elseif ($seen.ContainsKey($id)) { $dup += $id } else { $seen[$id] = $true }
        if (-not ([string](Get-Path $d @('LogicalName'))).Trim()) { $noName++ }
        $cls = [string](Get-Path $d @('DeviceClass'))
        if ($classes -notcontains $cls -and -not ($classes | Where-Object { $_ -ieq $cls })) { $badClass += "'$cls' (device '$id')" }
        $v = [string](Get-Path $d @('Vendor')); if ($v -and -not ($vendors | Where-Object { $_ -ieq $v })) { $badVendor += "'$v' (device '$id')" }
        $atm = [string](Get-Path $d @('AtmId')); if ($atm.Trim() -and $agentId -and $atm.Trim() -cne ([string]$agentId).Trim()) { $badAtm += "'$atm' (device '$id')" }
    }
    Add 'AGT-006' $(if ($noName -eq 0) { 'PASS' } else { 'FAIL' }) 'Every monitored device has an XFS LogicalName.'
    Add 'AGT-007' $(if ($badClass.Count -eq 0) { 'PASS' } else { 'FAIL' }) $(if ($badClass.Count) { "DeviceClass not supported: $($badClass -join ', '). The Agent accepts: $($classes -join ', ')." } else { "Every DeviceClass is one of: $($classes -join ', ')." })
    Add 'AGT-008' $(if ($dup.Count -eq 0 -and $noId -eq 0) { 'PASS' } else { 'FAIL' }) $(if ($dup.Count -or $noId) { "DeviceId problems: $(if ($noId) { "$noId missing" }) $(if ($dup.Count) { "used more than once: $($dup -join ', ')" })." } else { 'Every DeviceId is present and unique.' })
    Add 'AGT-009' $(if ($badAtm.Count -eq 0) { 'PASS' } else { 'FAIL' }) $(if ($badAtm.Count) { "AtmId differs from Agent:AgentId '$agentId': $($badAtm -join ', '). One agent monitors one ATM; leave AtmId out to use the AgentId." } else { 'AtmId (where given) equals Agent:AgentId.' })
    $badTime = @()
    foreach ($n in @(@('Monitoring', 'DefaultPollInterval'), @('Monitoring', 'FailureRetryInterval'), @('Agent', 'HeartbeatInterval'), @('Agent', 'HealthCheckInterval'))) {
        $v = Effective $n; $ts = [TimeSpan]::Zero
        if ($null -ne $v -and (-not [TimeSpan]::TryParse([string]$v, [ref]$ts) -or $ts -le [TimeSpan]::Zero)) { $badTime += "$($n -join ':')='$v'" }
    }
    $pi = Get-Path (Get-Path $cfg @('Monitoring')) @('PollIntervals')
    if ($pi) { foreach ($p in $pi.PSObject.Properties) { $ts = [TimeSpan]::Zero; if (-not [TimeSpan]::TryParse([string]$p.Value, [ref]$ts) -or $ts -le [TimeSpan]::Zero) { $badTime += "Monitoring:PollIntervals:$($p.Name)='$($p.Value)'" } } }
    Add 'AGT-010' $(if ($badTime.Count -eq 0) { 'PASS' } else { 'FAIL' }) $(if ($badTime.Count) { "Intervals must be a time span above zero (for example 00:00:30): $($badTime -join ', ')." } else { 'Polling and heartbeat intervals are valid.' })
    Add 'AGT-012' $(if ($badVendor.Count -eq 0) { 'PASS' } else { 'FAIL' }) $(if ($badVendor.Count) { "Vendor not supported: $($badVendor -join ', '). Accepted: $($vendors -join ', ')." } else { 'Every Vendor (where given) is a supported value.' })
    $r
}

# Runs the Agent's OWN validator on a site file, without starting any monitoring: ATM360.Agent.exe --validate-config --config-file=<file> --Agent:DataDirectory=<scratch>.
# Returns { Ran; ExitCode; Lines } where Lines are the problems it printed. Ran = $false when the exe could not be started.
function Invoke-AgentConfigValidator([Parameter(Mandatory)][string]$AgentExe, [Parameter(Mandatory)][string]$ConfigPath, [Parameter(Mandatory)][string]$ScratchDirectory) {
    $cfg = Resolve-AbsolutePath $ConfigPath; $scratch = Resolve-AbsolutePath $ScratchDirectory
    New-Item -ItemType Directory -Force -Path $scratch | Out-Null
    $ErrorActionPreference = 'Continue'   # a native program's stderr must not become a terminating error in Windows PowerShell 5.1
    try { $out = @(& $AgentExe '--validate-config' "--config-file=$cfg" "--Agent:DataDirectory=$scratch" 2>&1 | ForEach-Object { "$_" }); $code = $LASTEXITCODE }
    catch { return [pscustomobject]@{ Ran = $false; ExitCode = -1; Lines = @("The Agent could not be started: $($_.Exception.Message)") } }
    $lines = @($out | ForEach-Object { $_.Trim() } | Where-Object { $_ -and $_ -ne 'Configuration is valid.' } | ForEach-Object { $_ -replace '^-\s*', '' })
    [pscustomobject]@{ Ran = $true; ExitCode = $code; Lines = $lines }
}

# Extracts the files the MSI would install, without installing anything (msiexec /a), so the Agent inside it can validate the site file BEFORE the real install. Returns the extracted agent exe path or $null.
function Expand-AgentFromMsi([Parameter(Mandatory)][string]$MsiPath, [Parameter(Mandatory)][string]$Destination, [string]$LogFile) {
    $msi = Resolve-AbsolutePath $MsiPath; $dest = Resolve-AbsolutePath $Destination
    New-Item -ItemType Directory -Force -Path $dest | Out-Null
    if (-not $LogFile) { $LogFile = Join-Path $dest 'extract.log' }
    $argLine = "/a $(ConvertTo-MsiArgument $msi) /qn /norestart TARGETDIR=$(ConvertTo-MsiArgument $dest) /l*v $(ConvertTo-MsiArgument (Resolve-AbsolutePath $LogFile))"
    $p = Start-Process -FilePath 'msiexec.exe' -ArgumentList $argLine -WorkingDirectory ([Environment]::SystemDirectory) -Wait -PassThru
    if ($p.ExitCode -ne 0) { return $null }
    $exe = Get-ChildItem -LiteralPath $dest -Recurse -Filter 'ATM360.Agent.exe' -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($exe) { $exe.FullName } else { $null }
}

# The preflight: one answer to "will the Agent accept this site file?" before anything is installed. Source = 'Agent' when the Agent inside the MSI (or -AgentExe) validated it;
# 'SchemaMirror' only when that was impossible (reported as a WARN, never silently). Policy rules apply in both cases.
function Test-AgentOnlyPreflight {
    param([Parameter(Mandatory)][string]$ConfigPath, [string]$MsiPath, [string]$AgentExe, [string]$ScratchRoot = (Join-Path ([IO.Path]::GetTempPath()) ('atm360-preflight-' + [guid]::NewGuid().ToString('N'))), [switch]$KeepScratch)
    $r = New-Object System.Collections.Generic.List[object]
    $cfgPath = Resolve-AbsolutePath $ConfigPath
    if (-not (Test-Path -LiteralPath $cfgPath -PathType Leaf)) { $r.Add([pscustomobject]@{ Id = 'CFG-000'; Status = 'FAIL'; Detail = "Configuration not found: $cfgPath" }); return $r }
    $json = Get-Content -LiteralPath $cfgPath -Raw
    $source = 'SchemaMirror'
    try {
        if (-not $AgentExe -and $MsiPath) { $AgentExe = Expand-AgentFromMsi -MsiPath $MsiPath -Destination (Join-Path $ScratchRoot 'extract') }
        if ($AgentExe -and (Test-Path -LiteralPath $AgentExe)) {
            $v = Invoke-AgentConfigValidator -AgentExe $AgentExe -ConfigPath $cfgPath -ScratchDirectory (Join-Path $ScratchRoot 'data')
            if ($v.Ran -and $v.ExitCode -in 0, 78) {
                $source = 'Agent'
                if ($v.ExitCode -eq 0) { $r.Add([pscustomobject]@{ Id = 'AGENT-CFG'; Status = 'PASS'; Detail = 'ATM360.Agent.exe --validate-config accepts this configuration.' }) }
                else { foreach ($l in $v.Lines) { $r.Add([pscustomobject]@{ Id = 'AGENT-CFG'; Status = 'FAIL'; Detail = $l }) } if (-not $v.Lines) { $r.Add([pscustomobject]@{ Id = 'AGENT-CFG'; Status = 'FAIL'; Detail = 'The Agent rejected the configuration (exit 78) without a message.' }) } }
            }
            else { $r.Add([pscustomobject]@{ Id = 'AGENT-CFG'; Status = 'WARN'; Detail = "The Agent's validator did not give a verdict (exit $($v.ExitCode): $($v.Lines -join '; ')). The schema mirror is used instead." }) }
        }
        elseif ($MsiPath -or $AgentExe) { $r.Add([pscustomobject]@{ Id = 'AGENT-CFG'; Status = 'WARN'; Detail = 'The Agent could not be extracted from the MSI to validate the file. The schema mirror is used instead.' }) }
    }
    finally { if (-not $KeepScratch -and (Test-Path -LiteralPath $ScratchRoot)) { Remove-Item -LiteralPath $ScratchRoot -Recurse -Force -ErrorAction SilentlyContinue } }
    foreach ($x in (Test-AgentOnlyConfiguration -Json $json -PolicyOnly:($source -eq 'Agent'))) { $r.Add($x) }
    if ($source -ne 'Agent') { $r.Add([pscustomobject]@{ Id = 'AGENT-SRC'; Status = 'WARN'; Detail = 'Validated by the PowerShell schema mirror, not by the Agent itself. Keep the Agent version in step with these scripts (they are shipped together).' }) }
    $r
}

# Checks an install folder: the Agent is there and nothing from the lab package is.
function Test-AgentOnlyLayout {
    param([Parameter(Mandatory)][string]$InstallPath)
    $r = New-Object System.Collections.Generic.List[object]
    $exe = Join-Path $InstallPath 'ATM360.Agent.exe'
    $r.Add([pscustomobject]@{ Id = 'LAY-001'; Status = $(if (Test-Path -LiteralPath $exe) { 'PASS' } else { 'FAIL' }); Detail = "ATM360.Agent.exe present in $InstallPath." })
    $found = @(Get-AgentOnlyExcluded | Where-Object {
        $name = $_
        Get-ChildItem -LiteralPath $InstallPath -Recurse -Force -ErrorAction SilentlyContinue | Where-Object { $_.FullName.Substring($InstallPath.Length) -match "(^|[\\/])$([regex]::Escape($name))" } | Select-Object -First 1 })
    $r.Add([pscustomobject]@{ Id = 'LAY-002'; Status = $(if ($found) { 'FAIL' } else { 'PASS' }); Detail = $(if ($found) { "Lab content found in an Agent-only install: $($found -join ', ')." } else { 'No Explorer, certification, simulator or lab files.' }) })
    $r
}

# LEVEL 2: hardware monitoring health, read from the heartbeat's Diagnostics block (written by the Agent itself). Statuses: PASS, WARN, FAIL, UNKNOWN. UNKNOWN means "not proved yet": it is
# never turned into PASS. Level 2 can be UNKNOWN or FAIL while Level 1 (the installation) passes, and the two are reported separately.
function Test-AgentHardwareHealth {
    param([Parameter(Mandatory)][string]$HeartbeatPath, [int]$MaxAgeSeconds = 120, [int]$StatusReadMaxAgeSeconds = 300, [datetime]$Now = [datetime]::UtcNow)
    $r = New-Object System.Collections.Generic.List[object]
    function Add($id, $status, $detail) { $r.Add([pscustomobject]@{ Id = $id; Status = $status; Detail = $detail; Level = 2 }) }
    function P($o, [string]$n) { if ($null -ne $o -and $o.PSObject.Properties[$n]) { $o.PSObject.Properties[$n].Value } else { $null } }
    function Utc($v) { if ($null -eq $v -or "$v" -eq '') { $null } else { ([datetime]$v).ToUniversalTime() } }
    if (-not (Test-Path -LiteralPath $HeartbeatPath)) { Add 'HW-000' 'UNKNOWN' "No heartbeat file at ${HeartbeatPath}: hardware monitoring cannot be assessed."; return $r }
    try { $h = Get-Content -LiteralPath $HeartbeatPath -Raw | ConvertFrom-Json } catch { Add 'HW-000' 'UNKNOWN' 'The heartbeat file is not valid JSON.'; return $r }
    $updated = Utc (P $h 'UpdatedUtc')
    if ($updated -and ($Now - $updated).TotalSeconds -gt $MaxAgeSeconds) { Add 'HW-000' 'UNKNOWN' "The heartbeat is $([int]($Now - $updated).TotalSeconds) s old: nothing current is known about the hardware."; return $r }
    $d = P $h 'Diagnostics'
    if ($null -eq $d) { Add 'HW-000' 'UNKNOWN' 'The heartbeat has no Diagnostics block (an Agent older than the diagnostics change): hardware monitoring cannot be assessed.'; return $r }
    $level = [string](P $d 'MonitoringLevel'); $configured = [int](P $d 'ConfiguredDevices'); $connected = [int](P $d 'ConnectedDevices'); $failed = [int](P $d 'FailedDevices')
    $failedIds = @(P $d 'FailedDeviceIds'); $starting = ($level -eq 'Starting')

    if (P $d 'XfsManagerConnected') { Add 'HW-001' 'PASS' 'The XFS manager is initialised (WFSStartUp succeeded).' }
    elseif ($starting) { Add 'HW-001' 'UNKNOWN' 'The XFS manager has not reported started yet (the Agent is still starting).' }
    else { Add 'HW-001' 'FAIL' 'The XFS manager is not initialised. Look in the Agent log for the XFS discovery lines (DLL path, registry roots).' }

    if ($configured -eq 0) { Add 'HW-002' 'FAIL' 'No devices are configured: nothing is monitored.' }
    elseif ($connected -eq $configured) { Add 'HW-002' 'PASS' "$connected of $configured configured devices are connected (last read succeeded)." }
    elseif ($connected -gt 0) { Add 'HW-002' 'WARN' "$connected of $configured devices are connected. Not connected: $($failedIds -join ', ')." }
    elseif ($starting) { Add 'HW-002' 'UNKNOWN' "0 of $configured devices have completed a read yet (starting)." }
    else { Add 'HW-002' 'FAIL' "0 of $configured devices are connected ($failed failed: $($failedIds -join ', ')). WFSOpen or WFSGetInfo is failing: check logical names and the XFS registry under this account." }

    $last = Utc (P $d 'LastSuccessfulStatusRead')
    if ($last -and ($Now - $last).TotalSeconds -le $StatusReadMaxAgeSeconds) { Add 'HW-003' 'PASS' "Last successful status read $([int]($Now - $last).TotalSeconds) s ago." }
    elseif ($last) { Add 'HW-003' 'FAIL' "Last successful status read was $([int]($Now - $last).TotalSeconds) s ago (limit $StatusReadMaxAgeSeconds s): reads have stopped." }
    elseif ($starting) { Add 'HW-003' 'UNKNOWN' 'No status read has succeeded yet (starting).' }
    else { Add 'HW-003' 'FAIL' 'No status read has ever succeeded.' }

    $subs = [int](P $d 'RegisteredEventSubscriptions')
    if ($subs -gt 0) { Add 'HW-004' 'PASS' "$subs device session(s) have registered for XFS events." }
    elseif ($connected -gt 0) { Add 'HW-004' 'FAIL' 'Devices are connected but none has registered for events (WFSRegister did not succeed).' }
    else { Add 'HW-004' 'UNKNOWN' 'No event registration yet (no device is connected).' }

    $ev = Utc (P $d 'LastEventReceived')
    if ($ev) { Add 'HW-005' 'PASS' "Last XFS event received $([int]($Now - $ev).TotalSeconds) s ago." }
    else { Add 'HW-005' 'UNKNOWN' 'No XFS event has been received yet. A quiet ATM may produce none: this is proved only by operating a device (door, card, printer cover).' }

    $ev2 = P $h 'Events'
    if ($ev2 -and (P $ev2 'DurableJournal') -and (P $ev2 'ProcessorRunning')) { Add 'HW-006' 'PASS' 'The event processor is running with a durable journal.' }
    elseif ($ev2) { Add 'HW-006' 'FAIL' "The event journal is not operational (processor running: $(P $ev2 'ProcessorRunning'), durable journal: $(P $ev2 'DurableJournal'))." }
    else { Add 'HW-006' 'UNKNOWN' 'The heartbeat has no event engine summary.' }

    $hs = [string](P $d 'HealthStatus'); $why = [string](P $d 'HealthReason')
    switch ($hs) {
        'Healthy' { Add 'HW-007' 'PASS' "Agent health is Healthy. $why" }
        'Degraded' { Add 'HW-007' 'WARN' "Agent health is Degraded: $why" }
        'Unhealthy' { Add 'HW-007' 'FAIL' "Agent health is Unhealthy: $why" }
        default { Add 'HW-007' 'UNKNOWN' "Agent health is $hs. $why" }
    }
    $r
}
