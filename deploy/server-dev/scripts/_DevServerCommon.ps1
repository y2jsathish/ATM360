# Shared helpers for the ATM360 DEV server package scripts. Dot-source: . "$PSScriptRoot\_DevServerCommon.ps1"
Set-StrictMode -Version Latest

$script:IsWin = ($PSVersionTable.PSVersion.Major -lt 6) -or $IsWindows

function Step([string]$Text, [switch]$DryRun) { Write-Host "[ATM360 dev server] $(if ($DryRun) { '[dry run] ' })$Text" }
function Write-Journal([string]$Path, [string]$Outcome, [string]$Text) {
    if (-not $Path) { return }
    $dir = Split-Path $Path -Parent; if ($dir -and -not (Test-Path $dir)) { New-Item -ItemType Directory -Force -Path $dir | Out-Null }
    Add-Content -LiteralPath $Path -Value (([ordered]@{ utc = [DateTime]::UtcNow.ToString('o'); user = [Environment]::UserName; outcome = $Outcome; text = $Text } | ConvertTo-Json -Compress))
}

# Fills {{Name}} placeholders from the parameter object. Refuses to leave one unfilled, and refuses any value that looks like a secret.
function Expand-Template([Parameter(Mandatory)][string]$Path, [Parameter(Mandatory)]$Parameters, [hashtable]$Extra = @{}) {
    $text = Get-Content -LiteralPath $Path -Raw
    $values = @{}
    foreach ($p in $Parameters.PSObject.Properties) { if ($p.Name -notlike '_*') { $values[$p.Name] = $p.Value } }
    foreach ($k in $Extra.Keys) { $values[$k] = $Extra[$k] }
    foreach ($k in @($values.Keys)) {
        $v = $values[$k]
        if ($v -is [bool]) { $values[$k] = $v.ToString().ToLowerInvariant() }
        elseif ($v -is [string] -and $k -match '(?i)password|secret|key|token' -and $k -ne 'ServerCertSubject') { throw "Parameter '$k' looks like a secret. Secrets are never written to configuration files." }
    }
    # Every value lands inside a JSON string, so backslash and quote are escaped.
    $text = [regex]::Replace($text, '\{\{(\w+)\}\}', { param($m) $n = $m.Groups[1].Value; if (-not $values.ContainsKey($n)) { throw "No value for {{$n}} in the parameters file." }; $s = [string]$values[$n]; $s.Replace('\', '\\').Replace('"', '\"') })
    $obj = $text | ConvertFrom-Json   # must be valid JSON after filling
    $obj.PSObject.Properties.Remove('_README')
    $obj | ConvertTo-Json -Depth 12
}

# Rules a rendered site configuration must satisfy (a subset of the production rules that also holds for DEV). Returns { Id; Status; Detail }.
function Test-DevSiteConfiguration([Parameter(Mandatory)][ValidateSet('Agent', 'User')][string]$Site, [Parameter(Mandatory)][string]$Json, [string]$AuthMode = 'DevToken') {
    $r = New-Object System.Collections.Generic.List[object]
    function Add($id, $ok, $detail, [switch]$Warn) { $r.Add([pscustomobject]@{ Id = "$Site-$id"; Status = $(if ($ok) { 'PASS' } elseif ($Warn) { 'WARN' } else { 'FAIL' }); Detail = $detail }) }
    function P($o, [string[]]$path) { foreach ($p in $path) { if ($null -eq $o -or $null -eq $o.PSObject.Properties[$p]) { return $null }; $o = $o.PSObject.Properties[$p].Value }; $o }
    try { $c = $Json | ConvertFrom-Json } catch { Add 'PARSE' $false 'Not valid JSON.'; return $r }
    $cs = [string](P $c @('ConnectionStrings', 'Atm360'))
    Add 'SQL-001' ($cs -match 'Integrated Security=(SSPI|true)' -and $cs -notmatch '(?i)(password|pwd)\s*=') 'SQL uses the service Windows identity; no password in the file.'
    Add 'SQL-002' ($cs -match '(?i)Encrypt=(True|Strict)') 'SQL connection is encrypted.'
    Add 'SQL-003' ($cs -notmatch '(?i)TrustServerCertificate=True') 'SQL server certificate is validated (TrustServerCertificate is not True).' -Warn
    Add 'API-001' ((P $c @('Api', 'Auth', 'DevelopmentSigningKey')) -in @($null, '')) 'No signing key in the configuration file (a DEV key reaches the service by environment variable only).'
    $k = P $c @('Kestrel', 'Endpoints', 'Https')
    Add 'TLS-001' ($k -and ([string]$k.Url) -like 'https://*') 'The only endpoint is HTTPS.'
    Add 'TLS-002' ($k -and -not [bool](P $k @('Certificate', 'AllowInvalid'))) 'The server certificate must be valid (AllowInvalid is false).'
    if ($Site -eq 'Agent') {
        Add 'AGT-001' ((P $c @('Api', 'Features', 'Ingest')) -eq $true -and (P $c @('Api', 'Features', 'Api')) -ne $true -and (P $c @('Api', 'Features', 'DashboardHub')) -ne $true) 'The agent site serves ingest only.'
        Add 'AGT-002' ([string](P $k @('ClientCertificateMode')) -eq 'RequireCertificate') 'Mutual TLS: a client certificate is required.'
        Add 'AGT-003' (-not [bool](P $c @('ConnectionStrings', 'Worker'))) 'No worker connection string on the agent site (least privilege: ingest role only).'
        foreach ($e in 'Alerting', 'HealthScoring', 'StatusDerivation', 'StatusProjection') { Add "AGT-$e" ((P $c @($e, 'Enabled')) -ne $true) "$e is off on the agent site." }
        $rev = [string](P $c @('Api', 'Auth', 'AgentRevocationMode')); Add 'AGT-REV' ($rev -in 'Online', 'Offline') "Certificate revocation checking is on ('$rev'). NoCheck is acceptable for a DEV CA without a CRL only." -Warn
    }
    else {
        Add 'USR-001' ((P $c @('Api', 'Features', 'Api')) -eq $true -and (P $c @('Api', 'Features', 'Ingest')) -ne $true) 'The user site serves the API and does not accept agent ingest.'
        Add 'USR-002' ((P $c @('Alerting', 'Enabled')) -eq $true -and (P $c @('StatusProjection', 'Enabled')) -eq $true -and (P $c @('StatusDerivation', 'Enabled')) -ne $true) 'Alert engine and status projection are on; the older status sweep is off (one status writer).'
        Add 'USR-003' ((P $c @('ConnectionStrings', 'Worker')) -and (P $c @('ConnectionStrings', 'Worker')) -ne $cs) 'A separate worker connection string exists.'
        Add 'USR-004' ([string](P $k @('ClientCertificateMode')) -ne 'RequireCertificate') 'The user site does not demand ATM client certificates.'
        if ($AuthMode -eq 'Oidc') { $a = [string](P $c @('Api', 'Auth', 'Authority')); Add 'USR-005' ($a -match '^https://' -and $a -notmatch 'example') "OIDC authority is HTTPS and not a placeholder ('$a')." }
        else { Add 'USR-005' $true 'AuthMode DevToken: bearer tokens signed with a DEV key. Development only; use Oidc for anything that holds real data.' -Warn }
    }
    $r
}

function Write-Results($Results) {
    foreach ($x in $Results) { $c = switch ($x.Status) { 'PASS' { 'Green' } 'WARN' { 'Yellow' } default { 'Red' } }; Write-Host ('{0,-4} {1,-14} {2}' -f $x.Status, $x.Id, $x.Detail) -ForegroundColor $c }
    @($Results | Where-Object Status -eq 'FAIL').Count
}

function Read-Json([string]$Path) { if (-not (Test-Path -LiteralPath $Path)) { throw "File not found: $Path" }; Get-Content -LiteralPath $Path -Raw | ConvertFrom-Json }
