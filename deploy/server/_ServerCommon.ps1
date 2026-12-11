# Shared, testable helpers for the ATM360 server package. Dot-source: . "$PSScriptRoot\_ServerCommon.ps1"
Set-StrictMode -Version Latest

function Merge-Json($Base, $Over) {
    # deep merge of two ConvertFrom-Json objects; Over wins; arrays are replaced
    if ($null -eq $Over) { return $Base }
    if ($Base -isnot [pscustomobject] -or $Over -isnot [pscustomobject]) { return $Over }
    $out = [ordered]@{}
    foreach ($p in $Base.PSObject.Properties) { $out[$p.Name] = $p.Value }
    foreach ($p in $Over.PSObject.Properties) { $out[$p.Name] = if ($out.Contains($p.Name)) { Merge-Json $out[$p.Name] $p.Value } else { $p.Value } }
    [pscustomobject]$out
}

# Builds appsettings.Production.json for one site from the existing example files plus an environment parameter object. No secrets are accepted or written.
function New-SiteConfiguration {
    param([Parameter(Mandatory)][ValidateSet('User', 'Agent')][string]$Site, [Parameter(Mandatory)]$Parameters, [Parameter(Mandatory)][string]$ExamplesRoot, [string]$NodeName = '')
    $example = if ($Site -eq 'User') { 'appsettings.UserSite.example.json' } else { 'appsettings.AgentSite.example.json' }
    $json = Get-Content -LiteralPath (Join-Path $ExamplesRoot $example) -Raw
    $conn = "Server=$($Parameters.SqlServer);Database=$($Parameters.Database);Integrated Security=SSPI;Encrypt=True;TrustServerCertificate=False"
    if ($Parameters.PSObject.Properties['MultiSubnetFailover'] -and $Parameters.MultiSubnetFailover) { $conn += ';MultiSubnetFailover=True;ConnectRetryCount=3;ConnectRetryInterval=10' }
    $cfg = $json | ConvertFrom-Json
    $cfg.ConnectionStrings.Atm360 = "$conn;Application Name=ATM360.$Site" + 'Site'
    if ($Site -eq 'User') { $cfg.ConnectionStrings.Worker = "$conn;Application Name=ATM360.Worker" }
    $logRoot = $Parameters.LogRoot.TrimEnd('\')
    $cfg.Api.LogDirectory = "$logRoot\$Site" + 'Site'
    if ($Site -eq 'User') {
        $cfg.Api.Auth.Authority = $Parameters.Authority
        if ($Parameters.PSObject.Properties['Audience'] -and $Parameters.Audience) { $cfg.Api.Auth.Audience = $Parameters.Audience }
    } else {
        $cfg.Api.Auth.AgentRevocationMode = $Parameters.AgentRevocationMode
    }
    # live backplane for both sites (the agent site only publishes); the Redis connection string is a secret when it holds a password, so it is NOT written: it
    # arrives as the machine environment variable Live__Redis__ConnectionString
    if ($Parameters.Backplane -and $Parameters.Backplane -ne 'None') {
        $live = [pscustomobject]@{ Live = [pscustomobject]@{ Backplane = $Parameters.Backplane; NodeName = $(if ($NodeName) { $NodeName } else { $env:COMPUTERNAME }); Presence = [pscustomobject]@{ FlushInterval = '00:00:30'; StaleAfter = '00:02:00' } } }
        if ($Parameters.Backplane -eq 'Redis') { $live.Live | Add-Member -NotePropertyName Redis -NotePropertyValue ([pscustomobject]@{ ChannelPrefix = 'atm360' }) }
        $cfg = Merge-Json $cfg $live
    }
    if ($Site -eq 'User' -and $Parameters.PSObject.Properties['FleetManagement']) { $cfg = Merge-Json $cfg ([pscustomobject]@{ FleetManagement = $Parameters.FleetManagement }) }
    $cfg | ConvertTo-Json -Depth 12
}

# Evaluates one site's configuration against the production rules of Phase 15 (sections 2, 5, 12). Returns { Id; Status; Detail }.
function Test-SiteConfiguration {
    param([Parameter(Mandatory)][ValidateSet('User', 'Agent')][string]$Site, [Parameter(Mandatory)][string]$Json, [ValidateSet('Lab', 'Uat', 'Production')][string]$Environment = 'Production', [switch]$MultiNode)
    $r = New-Object System.Collections.Generic.List[object]
    function Add($id, $ok, $detail, [switch]$Warn) { $r.Add([pscustomobject]@{ Id = "$Site-$id"; Status = $(if ($ok) { 'PASS' } elseif ($Warn) { 'WARN' } else { 'FAIL' }); Detail = $detail }) }
    function Get-P($o, [string[]]$path) { foreach ($p in $path) { if ($null -eq $o -or $null -eq $o.PSObject.Properties[$p]) { return $null }; $o = $o.PSObject.Properties[$p].Value }; $o }
    try { $c = $Json | ConvertFrom-Json } catch { Add 'PARSE' $false 'Not valid JSON.'; return $r }

    $cs = [string](Get-P $c @('ConnectionStrings', 'Atm360'))
    Add 'SQL-001' ([bool]$cs) 'ConnectionStrings:Atm360 is set.'
    Add 'SQL-002' ($cs -match 'Integrated Security=(SSPI|true)' -and $cs -notmatch '(?i)(password|pwd)\s*=') 'Windows integrated authentication, no password in the file (use a gMSA).'
    Add 'SQL-003' ($cs -match '(?i)Encrypt=(True|Strict)' -and $cs -notmatch '(?i)TrustServerCertificate=True') 'Encrypt=True and TrustServerCertificate is not True (a real SQL Server certificate).'
    Add 'SQL-004' ($cs -match 'MultiSubnetFailover=True') 'MultiSubnetFailover=True for an availability group listener.' -Warn
    $flags = Get-P $c @('Api', 'Features')
    Add 'API-001' ((Get-P $c @('Api', 'Features', 'OpenApi')) -ne $true) 'OpenAPI endpoint is off.'
    Add 'API-002' ([string]::IsNullOrWhiteSpace((Get-P $c @('Api', 'Auth', 'DevelopmentSigningKey')))) 'No development signing key.'
    $log = [string](Get-P $c @('Api', 'LogDirectory')); Add 'API-003' ([bool]$log) "Log directory is set ($log)."
    $workerSet = [bool](Get-P $c @('ConnectionStrings', 'Worker'))
    if ($Site -eq 'User') {
        Add 'USR-001' ((Get-P $c @('Api', 'Features', 'Api')) -eq $true -and (Get-P $c @('Api', 'Features', 'Ingest')) -ne $true) 'The user site serves the API and does not accept agent ingest.'
        $auth = [string](Get-P $c @('Api', 'Auth', 'Authority'))
        Add 'USR-002' ($auth -match '^https://' -and $auth -notmatch 'example\.') "OIDC authority is HTTPS and not the placeholder ('$auth')."
        Add 'USR-003' ((Get-P $c @('Api', 'Auth', 'RequireHttpsMetadata')) -ne $false) 'RequireHttpsMetadata stays true.'
        Add 'USR-004' ($workerSet -and (Get-P $c @('ConnectionStrings', 'Worker')) -ne $cs) 'A separate worker connection string exists (the code requires it to differ from the API string).'
        foreach ($e in 'Alerting', 'HealthScoring', 'StatusProjection') { Add "USR-$e" ((Get-P $c @($e, 'Enabled')) -eq $true) "$e is enabled on the user site (leader-elected by a SQL application lock)." }
        $bp = Get-P $c @('Live', 'Backplane')
        Add 'USR-BP' (-not $MultiNode -or ($bp -and $bp -ne 'None')) 'A live backplane (Redis or Azure SignalR) is configured when there is more than one user-site node.'
        if ($null -ne (Get-P $c @('RemoteOperations', 'Enabled')) -and (Get-P $c @('RemoteOperations', 'Enabled')) -eq $true) { Add 'USR-RO' $false 'Remote operations are ON. That needs the Phase 17 hardening checklist and its own sign-off.' -Warn }
    } else {
        Add 'AGT-001' ((Get-P $c @('Api', 'Features', 'Ingest')) -eq $true -and (Get-P $c @('Api', 'Features', 'Api')) -ne $true -and (Get-P $c @('Api', 'Features', 'DashboardHub')) -ne $true) 'The agent site serves ingest only.'
        Add 'AGT-002' (-not $workerSet) 'No worker connection string on the agent site.'
        foreach ($e in 'Alerting', 'HealthScoring', 'StatusDerivation', 'StatusProjection') { Add "AGT-$e" ((Get-P $c @($e, 'Enabled')) -ne $true) "$e is off on the agent site." }
        $rev = [string](Get-P $c @('Api', 'Auth', 'AgentRevocationMode'))
        Add 'AGT-REV' ($rev -in @('Online', 'Offline')) "Agent certificate revocation checking is on ('$rev'). NoCheck means a stolen ATM certificate cannot be cut off." -Warn:($Environment -ne 'Production')
    }
    $r
}

function Write-Results($Results) {
    foreach ($x in $Results) { $c = switch ($x.Status) { 'PASS' { 'Green' } 'WARN' { 'Yellow' } default { 'Red' } }; Write-Host ('{0,-4} {1,-14} {2}' -f $x.Status, $x.Id, $x.Detail) -ForegroundColor $c }
    @($Results | Where-Object Status -eq 'FAIL').Count
}
function Step([string]$text, [switch]$DryRun) { Write-Host "[ATM360 server] $(if ($DryRun) { '[dry run] ' })$text" }
