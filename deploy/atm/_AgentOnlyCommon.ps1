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
function Test-AgentOnlyConfiguration {
    param([Parameter(Mandatory)][string]$Json, [string]$DefaultsJson = '{}')
    $r = New-Object System.Collections.Generic.List[object]
    function Add($id, $status, $detail) { $r.Add([pscustomobject]@{ Id = $id; Status = $status; Detail = $detail }) }
    try { $cfg = $Json | ConvertFrom-Json; $def = $DefaultsJson | ConvertFrom-Json } catch { Add 'AGT-PARSE' 'FAIL' "Configuration is not valid JSON: $($_.Exception.Message)"; return $r }
    function Get-Path($o, [string[]]$path) { foreach ($p in $path) { if ($null -eq $o -or $null -eq $o.PSObject.Properties[$p]) { return $null }; $o = $o.PSObject.Properties[$p].Value }; $o }
    function Effective($path) { $v = Get-Path $cfg $path; if ($null -ne $v) { $v } else { Get-Path $def $path } }

    $agentId = Effective @('Agent', 'AgentId')
    Add 'AGT-001' $(if ($agentId -match '^[A-Za-z0-9_-]{1,32}$') { 'PASS' } else { 'FAIL' }) "Agent:AgentId is set (1-32 letters, digits, '-' or '_'): '$agentId'."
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
    Add 'AGT-005' $(if ($devs.Count -gt 0) { 'PASS' } else { 'WARN' }) "$($devs.Count) monitored device(s) configured (use ATM360.Agent.exe --discover-devices to list the logical names)."
    $noName = @($devs | Where-Object { -not $_.LogicalName })
    Add 'AGT-006' $(if ($noName.Count -eq 0) { 'PASS' } else { 'FAIL' }) 'Every monitored device has an XFS LogicalName.'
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
