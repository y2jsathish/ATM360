# Shared, testable helpers for the ATM lab package. Dot-source: . "$PSScriptRoot\_AtmCommon.ps1". Pure functions where possible so they run in offline tests.
Set-StrictMode -Version Latest

$script:VendorMap = @{ DN = 'DieboldNixdorf'; DieboldNixdorf = 'DieboldNixdorf'; NCR = 'NCR'; Hyosung = 'Hyosung'; GRG = 'GRG'; OKI = 'OKI' }
$script:ClientAuthEku = '1.3.6.1.5.5.7.3.2'

# The DeviceClass and VendorType names the Agent accepts. This is a MIRROR of src\Devices\ATM.Devices.Abstractions\Enums.cs, used only when the Agent's own validator cannot be run
# (see Test-AgentOnlyPreflight). The package tests compare these lists with the C# enums, so the mirror cannot silently drift.
function Get-AgentDeviceClasses { @('CardReader', 'CashDispenser', 'CashRecycler', 'ReceiptPrinter', 'PinPad', 'Siu', 'Other', 'CashAcceptor') }
function Get-AgentVendorNames { @('Unknown', 'DieboldNixdorf', 'NCR', 'Hyosung', 'GRG', 'OKI', 'GenericXfs') }

function ConvertTo-AgentVendor([string]$Vendor) {
    if (-not $script:VendorMap.ContainsKey($Vendor)) { throw "Vendor '$Vendor' is not a supported lab vendor (DN, NCR, Hyosung, GRG, OKI)." }
    $script:VendorMap[$Vendor]
}

# Renders the site configuration (appsettings.Local.json). Values never include secrets: the certificate is referred to by thumbprint only.
function New-LabConfiguration {
    param([Parameter(Mandatory)][string]$TerminalId, [Parameter(Mandatory)][string]$Vendor, [string]$ServerUrl, [string]$CertificateThumbprint,
          [string]$DataDirectory = $(if ($env:ProgramData) { Join-Path $env:ProgramData 'ATM360' } else { 'C:\ProgramData\ATM360' }))
    $v = ConvertTo-AgentVendor $Vendor
    if ($TerminalId -notmatch '^[A-Za-z0-9_-]{1,32}$') { throw "TerminalId '$TerminalId' must be 1-32 letters, digits, '-' or '_'." }
    $dev = { param($suffix, $class, $logical) [ordered]@{ DeviceId = "$TerminalId-$suffix"; AtmId = $TerminalId; DeviceClass = $class; LogicalName = $logical; Vendor = $v } }
    $cfg = [ordered]@{
        Agent      = [ordered]@{ AgentId = $TerminalId; DataDirectory = $DataDirectory }
        Transport  = [ordered]@{ Enabled = [bool]$ServerUrl; ServerUrl = $ServerUrl; TerminalId = $TerminalId; CertificateThumbprint = $CertificateThumbprint
                                 CertificateStoreLocation = 'LocalMachine'; CertificateStoreName = 'My' }
        Monitoring = [ordered]@{ Devices = @(
            (& $dev 'CDM' 'CashDispenser' 'CashDispenser1'), (& $dev 'IDC' 'CardReader' 'IDCardReader1'), (& $dev 'PTR' 'ReceiptPrinter' 'ReceiptPrinter1'),
            (& $dev 'PIN' 'PinPad' 'PinPad1'), (& $dev 'SIU' 'Siu' 'SIU1')) }
        EventProcessing = [ordered]@{ JournalRetention = '7.00:00:00' }
        # Lab restriction, written explicitly so a reviewer can see it: no remote operations, no self-healing, no commands from the server.
        RemoteOperations = [ordered]@{ Agent = [ordered]@{ Enabled = $false; SelfHealing = [ordered]@{ Enabled = $false }; VynamicView = [ordered]@{ Enabled = $false } } }
    }
    $cfg | ConvertTo-Json -Depth 8
}

# Merges the package defaults and the site file the way the agent does (the site file wins), then evaluates the lab restrictions.
# Returns objects { Id; Status = PASS|FAIL; Detail }. FAIL means the machine is not a valid read-only lab machine.
function Test-LabConfiguration {
    param([Parameter(Mandatory)][string]$Json, [string]$DefaultsJson = '{}')
    $r = New-Object System.Collections.Generic.List[object]
    function Add($id, $ok, $detail) { $r.Add([pscustomobject]@{ Id = $id; Status = $(if ($ok) { 'PASS' } else { 'FAIL' }); Detail = $detail }) }
    try { $cfg = $Json | ConvertFrom-Json; $def = $DefaultsJson | ConvertFrom-Json } catch { Add 'CFG-PARSE' $false "Configuration is not valid JSON: $($_.Exception.Message)"; return $r }
    function Get-Path($o, [string[]]$path) { foreach ($p in $path) { if ($null -eq $o -or $null -eq $o.PSObject.Properties[$p]) { return $null }; $o = $o.PSObject.Properties[$p].Value }; $o }
    function Effective($path) { $v = Get-Path $cfg $path; if ($null -ne $v) { $v } else { Get-Path $def $path } }

    $ro = Effective @('RemoteOperations', 'Agent', 'Enabled')
    Add 'LAB-001' ($ro -ne $true) 'Remote operations are not enabled on a lab machine (no commands are accepted from the server).'
    $sh = Effective @('RemoteOperations', 'Agent', 'SelfHealing', 'Enabled')
    Add 'LAB-002' ($sh -ne $true) 'Self-healing is not enabled (the agent must not restart or change anything on the ATM).'
    $te = Effective @('Transport', 'Enabled')
    if ($te -eq $true) {
        $url = Effective @('Transport', 'ServerUrl'); $thumb = Effective @('Transport', 'CertificateThumbprint')
        Add 'LAB-003' ([bool]($url -match '^https://')) "Server URL uses HTTPS ('$url')."
        Add 'LAB-004' ([bool]($thumb -match '^[0-9A-Fa-f]{40}$')) 'A client certificate thumbprint (40 hex characters) is configured: certificate authentication, no shared secret.'
    } else { Add 'LAB-003' $true 'Transport is off: the agent works locally only (offline lab).' }
    $secretKeys = [regex]::Matches($Json, '"(?<k>[^"]*(password|secret|token|apikey|connectionstring|privatekey)[^"]*)"\s*:', 'IgnoreCase') | ForEach-Object { $_.Groups['k'].Value }
    Add 'LAB-005' (-not $secretKeys) $(if ($secretKeys) { "Secret-like keys in the configuration: $($secretKeys -join ', '). Configuration files must hold no secrets." } else { 'No secret-like keys in the configuration.' })
    $devs = Effective @('Monitoring', 'Devices')
    $classes = @(@($devs) | Where-Object { $_ } | ForEach-Object { $_.DeviceClass })
    $known = Get-AgentDeviceClasses
    $bad = $classes | Where-Object { $_ -notin $known }
    Add 'LAB-006' (-not $bad) $(if ($bad) { "Unknown device classes: $($bad -join ', ')" } else { 'Only known monitored device classes are configured.' })
    $r
}

# A lab client certificate must be in date, hold a private key, allow client authentication, name the terminal in its subject, and chain to a trusted root.
function Test-LabCertificate {
    param([Parameter(Mandatory)][System.Security.Cryptography.X509Certificates.X509Certificate2]$Certificate, [Parameter(Mandatory)][string]$TerminalId,
          [datetime]$Now = [datetime]::UtcNow, [int]$WarnDays = 30, [System.Security.Cryptography.X509Certificates.X509Certificate2[]]$ExtraRoots)
    $r = New-Object System.Collections.Generic.List[object]
    function Add($id, $ok, $detail, $warn = $false) { $r.Add([pscustomobject]@{ Id = $id; Status = $(if ($ok) { 'PASS' } elseif ($warn) { 'WARN' } else { 'FAIL' }); Detail = $detail }) }
    Add 'CERT-001' ($Certificate.HasPrivateKey) 'The certificate has a private key on this machine (it is never packaged or copied).'
    Add 'CERT-002' (($Certificate.NotBefore.ToUniversalTime() -le $Now) -and ($Certificate.NotAfter.ToUniversalTime() -gt $Now)) "Valid from $($Certificate.NotBefore.ToString('yyyy-MM-dd')) to $($Certificate.NotAfter.ToString('yyyy-MM-dd'))."
    $days = ($Certificate.NotAfter.ToUniversalTime() - $Now).TotalDays
    Add 'CERT-003' ($days -ge $WarnDays) "Expires in $([int]$days) days (warning below $WarnDays)." $true
    $eku = @($Certificate.Extensions | Where-Object { $_ -is [System.Security.Cryptography.X509Certificates.X509EnhancedKeyUsageExtension] } | ForEach-Object { $_.EnhancedKeyUsages } | ForEach-Object { $_.Value })
    Add 'CERT-004' ($eku -contains $script:ClientAuthEku) 'The certificate allows client authentication.'
    $cn = if ($Certificate.Subject -match 'CN=([^,]+)') { $Matches[1] } else { '' }
    Add 'CERT-005' ($cn -eq $TerminalId) "Subject CN '$cn' equals the terminal id '$TerminalId' (the server derives the identity from it)."
    $chain = New-Object System.Security.Cryptography.X509Certificates.X509Chain
    $chain.ChainPolicy.RevocationMode = 'NoCheck'    # revocation is the server's job; an offline ATM cannot reach the CRL
    if ($ExtraRoots) { $chain.ChainPolicy.TrustMode = 'CustomRootTrust'; foreach ($c in $ExtraRoots) { [void]$chain.ChainPolicy.CustomTrustStore.Add($c) } }
    Add 'CERT-006' ($chain.Build($Certificate)) 'The certificate chains to a trusted root.'
    $r
}

function Test-Heartbeat([string]$Path, [int]$MaxAgeSeconds = 120, [datetime]$Now = [datetime]::UtcNow) {
    if (-not (Test-Path -LiteralPath $Path)) { return [pscustomobject]@{ Id = 'HB-001'; Status = 'FAIL'; Detail = "No heartbeat file at $Path." } }
    try { $h = Get-Content -LiteralPath $Path -Raw | ConvertFrom-Json } catch { return [pscustomobject]@{ Id = 'HB-001'; Status = 'FAIL'; Detail = 'The heartbeat file is not valid JSON.' } }
    $age = ($Now - ([datetime]$h.UpdatedUtc).ToUniversalTime()).TotalSeconds
    $ok = ($h.State -eq 'Running') -and ($age -le $MaxAgeSeconds)
    [pscustomobject]@{ Id = 'HB-001'; Status = $(if ($ok) { 'PASS' } else { 'FAIL' }); Detail = "State $($h.State), updated $([int]$age) s ago (limit $MaxAgeSeconds s). This proves the process is alive; it does not prove the hardware is monitored (see level 2)." }
}

# Compares installed files with SHA256SUMS.txt shipped in the package. Detects a modified or missing file (for example a tampered executable).
function Test-PackageIntegrity([string]$Root, [string]$SumsFile = (Join-Path $Root 'SHA256SUMS.txt')) {
    if (-not (Test-Path -LiteralPath $SumsFile)) { return [pscustomobject]@{ Id = 'INT-001'; Status = 'FAIL'; Detail = "No SHA256SUMS.txt in $Root." } }
    # SHA256SUMS.txt lists the staged tree (agent/, explorer/, certification/, scripts/, root/); the installed folders have friendlier names.
    $map = @{ 'agent/' = 'Agent/'; 'explorer/' = 'XfsExplorer/'; 'certification/' = 'VendorCertification/'; 'scripts/' = 'scripts/'; 'root/' = '' }
    $bad = @()
    foreach ($line in Get-Content -LiteralPath $SumsFile) {
        if ($line -notmatch '^([0-9a-f]{64})  (.+)$') { continue }
        $hash = $Matches[1]; $rel = $Matches[2]
        foreach ($k in $map.Keys) { if ($rel.StartsWith($k)) { $rel = $map[$k] + $rel.Substring($k.Length); break } }
        $p = Join-Path $Root $rel
        if (-not (Test-Path -LiteralPath $p)) { $bad += "missing $rel" }
        elseif ((Get-FileHash -LiteralPath $p -Algorithm SHA256).Hash.ToLower() -ne $hash) { $bad += "changed $rel" }
    }
    [pscustomobject]@{ Id = 'INT-001'; Status = $(if ($bad) { 'FAIL' } else { 'PASS' }); Detail = $(if ($bad) { ($bad | Select-Object -First 5) -join '; ' } else { 'Every installed file matches the package hashes.' }) }
}

function Write-Results($Results) {
    foreach ($x in $Results) { $c = switch ($x.Status) { 'PASS' { 'Green' } 'WARN' { 'Yellow' } 'UNKNOWN' { 'Yellow' } default { 'Red' } }; Write-Host ('{0,-4} {1,-9} {2}' -f $x.Status, $x.Id, $x.Detail) -ForegroundColor $c }
    @($Results | Where-Object Status -eq 'FAIL').Count
}

# ---- Windows-only helpers (not exercised by the offline tests; they wrap the same sc.exe and icacls calls as deploy\windows\Install-Atm360Agent.ps1) ----
function Step([string]$text, [switch]$DryRun) { Write-Host "[ATM360 lab] $(if ($DryRun) { '[dry run] ' })$text" }

function Set-AgentServiceConfiguration([string]$ServiceName = 'ATM360Agent') {
    # delayed automatic start (the XFS manager and the providers start with the ATM application); growing restart delays are the crash-loop protection
    & sc.exe config $ServiceName start= delayed-auto | Out-Null; if ($LASTEXITCODE -ne 0) { throw "sc config failed ($LASTEXITCODE)." }
    & sc.exe failure $ServiceName reset= 86400 actions= restart/60000/restart/300000/restart/900000 | Out-Null; if ($LASTEXITCODE -ne 0) { throw "sc failure failed ($LASTEXITCODE)." }
    & sc.exe failureflag $ServiceName 1 | Out-Null
}

function Set-DataDirectoryAcl([string]$DataDirectory) {
    New-Item -ItemType Directory -Force -Path $DataDirectory | Out-Null
    & icacls.exe $DataDirectory /inheritance:r /grant:r 'NT AUTHORITY\SYSTEM:(OI)(CI)F' 'BUILTIN\Administrators:(OI)(CI)F' | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "Could not restrict $DataDirectory (icacls $LASTEXITCODE)." }
}

function Get-InstalledLabVersion {
    $k = Get-ItemProperty -Path 'HKLM:\SOFTWARE\WOW6432Node\ATM360\Lab' -ErrorAction SilentlyContinue
    if (-not $k) { $k = Get-ItemProperty -Path 'HKLM:\SOFTWARE\ATM360\Lab' -ErrorAction SilentlyContinue }
    if ($k) { $k.Version } else { $null }
}

# ---- MSI handling (shared by the Agent-only and the lab scripts) ----

# Resolves a path against the PowerShell location (not the process working directory, which differs: msiexec started from here would resolve a relative path
# against the process directory and fail with 1619). Does not require the path to exist.
function Resolve-AbsolutePath([Parameter(Mandatory)][string]$Path) {
    if ([string]::IsNullOrWhiteSpace($Path)) { throw 'A path is empty.' }
    $p = $Path.Trim().Trim('"')
    if ($p.IndexOfAny([IO.Path]::GetInvalidPathChars()) -ge 0) { throw "The path '$Path' contains an invalid character." }
    $full = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($p)
    [IO.Path]::GetFullPath($full)
}

# What the Windows Installer exit codes mean, and what to do about them. Success = the package is in the intended state.
function Get-MsiExitCodeInfo([int]$Code) {
    $t = @{
        0    = @('ERROR_SUCCESS', 'The action completed successfully.', '')
        3010 = @('ERROR_SUCCESS_REBOOT_REQUIRED', 'Completed; a restart is needed to finish.', 'Schedule a restart. The agent works without it.')
        1641 = @('ERROR_SUCCESS_REBOOT_INITIATED', 'Completed; the installer started a restart.', 'Use /norestart; check why a restart was started.')
        1602 = @('ERROR_INSTALL_USEREXIT', 'The installation was cancelled.', 'Run it again.')
        1603 = @('ERROR_INSTALL_FAILURE', 'Fatal error during installation.', 'Read the verbose MSI log: search for "Return value 3" and the lines just above it.')
        1605 = @('ERROR_UNKNOWN_PRODUCT', 'This product is not installed.', 'Nothing to uninstall or repair.')
        1618 = @('ERROR_INSTALL_ALREADY_RUNNING', 'Another installation is already in progress.', 'Wait for it to finish (or for Windows Update), then run again.')
        1619 = @('ERROR_INSTALL_PACKAGE_OPEN_FAILED', 'The installation package could not be opened.', 'Use an absolute path to a complete, readable .msi. Check the file is not blocked, truncated or on an unavailable share.')
        1620 = @('ERROR_INSTALL_PACKAGE_INVALID', 'The installation package is not a valid Windows Installer package.', 'The file is damaged or is not an MSI. Download it again and check its SHA-256.')
        1601 = @('ERROR_INSTALL_SERVICE_FAILURE', 'The Windows Installer service could not be accessed.', 'Start the Windows Installer service (msiserver) or repair it.')
        1624 = @('ERROR_INSTALL_TRANSFORM_FAILURE', 'Error applying transforms.', 'Do not pass transforms.')
        1625 = @('ERROR_INSTALL_PACKAGE_REJECTED', 'The installation is forbidden by system policy.', 'Ask the administrator who manages Windows Installer policy.')
        1633 = @('ERROR_INSTALL_PLATFORM_UNSUPPORTED', 'This package is not supported on this platform.', 'The Agent MSI is x86; it needs 32-bit capable Windows.')
        1638 = @('ERROR_PRODUCT_VERSION', 'Another version of this product is already installed.', 'A newer version is installed (downgrades are refused by design). Use Rollback or uninstall first.')
        1639 = @('ERROR_INVALID_COMMAND_LINE', 'Invalid command-line argument.', 'This is a script defect: report the command line from the log.')
        1925 = @('ERROR_INSTALL_ELEVATE', 'You do not have sufficient privileges.', 'Run from an elevated (administrator) prompt.')
    }
    if ($t.ContainsKey($Code)) { $e = $t[$Code] } else { $e = @("MSI_$Code", "Windows Installer returned $Code.", 'See the verbose MSI log; the number is documented as a Windows Installer error code (or a Win32 error).') }
    [pscustomobject]@{ Code = $Code; Name = $e[0]; Meaning = $e[1]; Hint = $e[2]; Success = ($Code -in 0, 3010, 1641); RebootRequired = ($Code -in 3010, 1641) }
}

# Quotes a value for the msiexec command line. The only quoting trap that matters on Windows is a trailing backslash before the closing quote; a literal quote
# cannot occur in a Windows path and is refused (an argument is data, never a place to add more arguments).
function ConvertTo-MsiArgument([Parameter(Mandatory)][string]$Value) {
    if ($Value -match '["\r\n\0]') { throw "Refusing to pass an argument containing a quote or control character to msiexec: $($Value -replace '[\r\n\0]', '?')" }
    if ($Value -eq '' -or $Value -match '[\s&|<>^()%!;,=]') { if ($Value.EndsWith('\')) { $Value += '\' }; return '"' + $Value + '"' }
    $Value
}

# Reads what a Windows Installer log says went wrong: the failing action, "Error NNNN" lines and the 1324/1619 notes. Best effort; returns an empty list when the log is missing.
function Get-MsiLogDiagnosis([string]$LogFile, [int]$Max = 8) {
    if (-not $LogFile -or -not (Test-Path -LiteralPath $LogFile)) { return @() }
    try { $lines = @(Get-Content -LiteralPath $LogFile -ErrorAction Stop) } catch { return @("(the log could not be read: $($_.Exception.Message))") }
    $hits = @($lines | Where-Object { $_ -match 'Return value 3|Error \d{4}|Note: 1: \d+|CustomAction .* returned actual error|Product: .* -- Error' })
    @($hits | Select-Object -Last $Max | ForEach-Object { $_.Trim() })
}

# Opens an MSI the way Windows Installer would and returns its identity, or says why it is unusable. Layers: file exists and is readable, has the OLE compound
# file signature (an MSI is one), and (on Windows) opens as an installer database with a ProductName/Version/Code. Never throws; returns Ok = $false and a Reason.
function Test-MsiPackage([Parameter(Mandatory)][string]$Path, [string]$ExpectedProductName = 'ATM360 Agent') {
    $r = [ordered]@{ Ok = $false; Reason = $null; Path = $Path; Size = 0; ProductName = $null; ProductVersion = $null; ProductCode = $null; UpgradeCode = $null; Manufacturer = $null; DatabaseChecked = $false }
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) { $r.Reason = "MSI not found: $Path"; return [pscustomobject]$r }
    $r.Size = (Get-Item -LiteralPath $Path).Length
    if ($r.Size -lt 4096) { $r.Reason = "The file is only $($r.Size) bytes: it is truncated or is not an MSI."; return [pscustomobject]$r }
    $head = New-Object byte[] 8
    try { $fs = [IO.File]::Open($Path, 'Open', 'Read', 'ReadWrite'); try { [void]$fs.Read($head, 0, 8) } finally { $fs.Dispose() } }
    catch { $r.Reason = "The file cannot be read ($($_.Exception.Message)). Check permissions and that no other program has it locked."; return [pscustomobject]$r }
    $sig = [byte[]](0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1)
    for ($i = 0; $i -lt 8; $i++) { if ($head[$i] -ne $sig[$i]) { $r.Reason = 'The file does not have the Windows Installer (compound file) signature: it is damaged or is not an MSI.'; return [pscustomobject]$r } }
    $com = $null
    try { $com = New-Object -ComObject WindowsInstaller.Installer } catch { $com = $null }
    if ($com) {
        try {
            $db = $com.GetType().InvokeMember('OpenDatabase', 'InvokeMethod', $null, $com, @($Path, 0))
            $r.DatabaseChecked = $true
            foreach ($name in 'ProductName', 'ProductVersion', 'ProductCode', 'UpgradeCode', 'Manufacturer') {
                $view = $db.GetType().InvokeMember('OpenView', 'InvokeMethod', $null, $db, @("SELECT `Value` FROM `Property` WHERE `Property`='$name'"))
                $view.GetType().InvokeMember('Execute', 'InvokeMethod', $null, $view, $null) | Out-Null
                $rec = $view.GetType().InvokeMember('Fetch', 'InvokeMethod', $null, $view, $null)
                if ($rec) { $r[$name] = $rec.GetType().InvokeMember('StringData', 'GetProperty', $null, $rec, @(1)) }
                $view.GetType().InvokeMember('Close', 'InvokeMethod', $null, $view, $null) | Out-Null
            }
        }
        catch { $r.Reason = "Windows Installer cannot open the package as a database ($($_.Exception.Message)). The MSI is corrupted."; return [pscustomobject]$r }
        finally { [void][Runtime.InteropServices.Marshal]::ReleaseComObject($com) }
        if (-not $r.ProductVersion -or -not $r.ProductCode) { $r.Reason = 'The package opens but has no ProductVersion/ProductCode: it is not an ATM360 package.'; return [pscustomobject]$r }
        if ($ExpectedProductName -and $r.ProductName -ne $ExpectedProductName) { $r.Reason = "The package is '$($r.ProductName)', expected '$ExpectedProductName'."; return [pscustomobject]$r }
    }
    $r.Ok = $true
    [pscustomobject]$r
}

# Runs msiexec with a verbose log and a defined result. Arguments are raw values, not pre-quoted: '/i', <path> or '/x', <product code>. A path given to /i, /x or /a is made
# absolute against the PowerShell location first, so a relative path cannot be re-read against a different working directory (the cause of 1619 with 1324 in the log).
# Returns the exit-code info; throws on failure with the meaning, the hint and the log lines that explain it. 1618 (another install running) is retried.
function Invoke-Msi([string[]]$Arguments, [string]$LogFile, [int]$BusyRetries = 3, [int]$BusyDelaySeconds = 20) {
    if (-not $LogFile) { throw 'Invoke-Msi needs a log file path.' }
    $LogFile = Resolve-AbsolutePath $LogFile
    New-Item -ItemType Directory -Force -Path (Split-Path -Parent $LogFile) | Out-Null
    $clean = New-Object System.Collections.Generic.List[string]
    for ($i = 0; $i -lt $Arguments.Count; $i++) {
        $a = ([string]$Arguments[$i]).Trim().Trim('"')
        $isMode = $a -match '^/[ixa]$'
        $clean.Add($a)
        if ($isMode -and ($i + 1) -lt $Arguments.Count) {
            $i++
            $v = ([string]$Arguments[$i]).Trim().Trim('"')
            if ($v -match '^\{[0-9A-Fa-f-]{36}\}$') { $clean.Add($v) }      # a product code: not a path
            else {
                $v = Resolve-AbsolutePath $v
                if (-not (Test-Path -LiteralPath $v -PathType Leaf)) { throw "MSI not found: $v" }
                $clean.Add($v)
            }
        }
    }
    $argLine = (@($clean | ForEach-Object { ConvertTo-MsiArgument $_ }) + @('/qn', '/norestart', '/l*v', (ConvertTo-MsiArgument $LogFile))) -join ' '
    $attempt = 0
    do {
        $p = Start-Process -FilePath 'msiexec.exe' -ArgumentList $argLine -WorkingDirectory ([Environment]::SystemDirectory) -Wait -PassThru
        $info = Get-MsiExitCodeInfo $p.ExitCode
        if ($p.ExitCode -ne 1618 -or $attempt -ge $BusyRetries) { break }
        $attempt++; Write-Warning "Another installation is running (1618). Waiting $BusyDelaySeconds s ($attempt of $BusyRetries)."; Start-Sleep -Seconds $BusyDelaySeconds
    } while ($true)
    if (-not $info.Success) {
        $why = @(Get-MsiLogDiagnosis $LogFile)
        $msg = "msiexec failed: $($info.Code) $($info.Name) - $($info.Meaning)"
        if ($info.Hint) { $msg += " $($info.Hint)" }
        $msg += " Log: $LogFile"
        if ($why.Count) { $msg += "`nFrom the log:`n  " + ($why -join "`n  ") }
        $e = New-Object System.Exception $msg
        $e.Data['MsiExitCode'] = $info.Code
        throw $e
    }
    if ($info.RebootRequired) { Write-Warning "A restart is pending ($($info.Code)). The agent works without it, but schedule one." }
    $info
}
