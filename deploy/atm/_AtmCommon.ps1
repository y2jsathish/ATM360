# Shared, testable helpers for the ATM lab package. Dot-source: . "$PSScriptRoot\_AtmCommon.ps1". Pure functions where possible so they run in offline tests.
Set-StrictMode -Version Latest

$script:VendorMap = @{ DN = 'DieboldNixdorf'; DieboldNixdorf = 'DieboldNixdorf'; NCR = 'NCR'; Hyosung = 'Hyosung'; GRG = 'GRG'; OKI = 'OKI' }
$script:ClientAuthEku = '1.3.6.1.5.5.7.3.2'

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
    $bad = $classes | Where-Object { $_ -notin @('CashDispenser', 'CardReader', 'ReceiptPrinter', 'PinPad', 'Siu', 'CashRecycler', 'Printer', 'Journal', 'Camera', 'Barcode', 'Deposit') }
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
    [pscustomobject]@{ Id = 'HB-001'; Status = $(if ($ok) { 'PASS' } else { 'FAIL' }); Detail = "State $($h.State), updated $([int]$age) s ago (limit $MaxAgeSeconds s), health $($h.Health)." }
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
    foreach ($x in $Results) { $c = switch ($x.Status) { 'PASS' { 'Green' } 'WARN' { 'Yellow' } default { 'Red' } }; Write-Host ('{0,-4} {1,-9} {2}' -f $x.Status, $x.Id, $x.Detail) -ForegroundColor $c }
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

function Invoke-Msi([string[]]$Arguments, [string]$LogFile) {
    $p = Start-Process -FilePath 'msiexec.exe' -ArgumentList ($Arguments + @('/qn', '/norestart', '/l*v', "`"$LogFile`"")) -Wait -PassThru
    if ($p.ExitCode -notin 0, 3010) { throw "msiexec failed with exit code $($p.ExitCode). Log: $LogFile" }
    if ($p.ExitCode -eq 3010) { Write-Warning 'A restart is pending (3010). The agent works without it, but schedule one.' }
}
