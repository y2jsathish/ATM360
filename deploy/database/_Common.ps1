# Shared helpers for the ATM360 database package scripts. Dot-source it: . "$PSScriptRoot\_Common.ps1"
Set-StrictMode -Version Latest

function Get-Manifest([string]$Path) {
    if (-not (Test-Path -LiteralPath $Path)) { throw "Manifest not found: $Path" }
    Get-Content -LiteralPath $Path -Raw | ConvertFrom-Json
}

# Resolves where the SQL files live: a built package (db\ and deploy-sql\ next to the scripts) or a repository checkout.
function Resolve-SqlRoots([string]$ScriptRoot, [string]$SqlRoot, [string]$DeploySqlRoot) {
    if (-not $SqlRoot) {
        $candidates = @((Join-Path $ScriptRoot 'db'), (Join-Path $ScriptRoot '..\..\db'))
        $SqlRoot = $candidates | Where-Object { Test-Path -LiteralPath (Join-Path $_ '00_Create_Database.sql') } | Select-Object -First 1
    }
    if (-not $DeploySqlRoot) {
        $candidates = @((Join-Path $ScriptRoot 'deploy-sql'), (Join-Path $ScriptRoot '..\sql'))
        $DeploySqlRoot = $candidates | Where-Object { Test-Path -LiteralPath (Join-Path $_ 'Verify-Deployment.sql') } | Select-Object -First 1
    }
    if (-not $SqlRoot) { throw 'The database scripts (00_Create_Database.sql ...) were not found. Pass -SqlRoot.' }
    if (-not $DeploySqlRoot) { throw 'Verify-Deployment.sql was not found. Pass -DeploySqlRoot.' }
    [pscustomobject]@{ Db = (Resolve-Path -LiteralPath $SqlRoot).Path; Deploy = (Resolve-Path -LiteralPath $DeploySqlRoot).Path }
}

# Runs one script with sqlcmd, or only prints the command when -DryRun is set. -b makes a SQL error a non-zero exit code; -I sets QUOTED_IDENTIFIER ON,
# which the filtered and computed-column indexes need. Authentication is Windows integrated (-E) unless -SqlUser is given (the password is then read
# from the environment variable named by -SqlPasswordEnv, never from the command line of this script).
function Invoke-SqlFile {
    param(
        [Parameter(Mandatory)][string]$Server,
        [Parameter(Mandatory)][string]$File,
        [hashtable]$Variables = @{},
        [switch]$DryRun,
        [string]$SqlCmd = 'sqlcmd',
        [string]$SqlUser,
        [string]$SqlPasswordEnv = 'ATM360_SQL_PASSWORD',
        [string]$Journal,
        [switch]$TrustServerCertificate
    )
    $sqlArgs = @('-S', $Server, '-b', '-I')
    if ($TrustServerCertificate) { $sqlArgs += '-C' }
    if ($SqlUser) { $sqlArgs += @('-U', $SqlUser) } else { $sqlArgs += '-E' }
    # A value that contains a space or ends in a backslash (C:\Program Files\...\DATA\, NT SERVICE\ATM360-AgentSite) cannot be passed safely to sqlcmd -v on the Windows command
    # line: sqlcmd merges the quoted arguments into one. (Verified failures on Windows.) sqlcmd also reads environment variables as scripting variables, so those values travel that way (set below, removed afterwards).
    $envVars = @{}
    $cmdVars = @{}
    foreach ($kv in $Variables.GetEnumerator()) { if ([string]$kv.Value -match '\s|\\$') { $envVars[$kv.Name] = [string]$kv.Value } else { $cmdVars[$kv.Name] = $kv.Value } }
    if ($cmdVars.Count -gt 0) { $sqlArgs += '-v'; $sqlArgs += ($cmdVars.GetEnumerator() | Sort-Object Name | ForEach-Object { "$($_.Name)=$($_.Value)" }) }
    $sqlArgs += @('-i', $File)
    $envNote = if ($envVars.Count -gt 0) { '(environment: ' + (($envVars.GetEnumerator() | Sort-Object Name | ForEach-Object { "$($_.Name)=$($_.Value)" }) -join '; ') + ') ' } else { '' }
    $display = "$envNote$SqlCmd " + (($sqlArgs | ForEach-Object { if ($_ -match '\s') { '"' + $_ + '"' } else { $_ } }) -join ' ')
    if ($DryRun) { Write-Host "[dry run] $display"; Write-Journal $Journal 'dry-run' $File; return }
    Write-Host "[ATM360] $(Split-Path $File -Leaf)"
    $env:SQLCMDPASSWORD = if ($SqlUser) { [Environment]::GetEnvironmentVariable($SqlPasswordEnv) } else { $null }
    foreach ($k in $envVars.Keys) { [Environment]::SetEnvironmentVariable($k, $envVars[$k], 'Process') }
    try { & $SqlCmd @sqlArgs; $code = $LASTEXITCODE } finally { Remove-Item Env:\SQLCMDPASSWORD -ErrorAction SilentlyContinue; foreach ($k in $envVars.Keys) { [Environment]::SetEnvironmentVariable($k, $null, 'Process') } }
    if ($code -ne 0) { Write-Journal $Journal 'failed' $File; throw "sqlcmd failed for $(Split-Path $File -Leaf) with exit code $code." }
    Write-Journal $Journal 'ok' $File
}

function Write-Journal([string]$Journal, [string]$Outcome, [string]$File) {
    if (-not $Journal) { return }
    $line = [ordered]@{ utc = [DateTime]::UtcNow.ToString('o'); user = [Environment]::UserName; outcome = $Outcome; file = (Split-Path $File -Leaf) } | ConvertTo-Json -Compress
    Add-Content -LiteralPath $Journal -Value $line
}

function Assert-EnvironmentRules([string]$Environment, [switch]$IncludeDevSeed, [switch]$SkipBackup, [string]$Mode, [switch]$DevOnlyOptions, [switch]$TrustServerCertificate, [switch]$SmallFiles, [switch]$NoAgentJobs) {
    if ($DevOnlyOptions -and $Environment -ne 'Dev') { throw "-SkipVerify is for Dev only, not $Environment." }
    if ($SmallFiles -and $Environment -notin @('Dev', 'Lab')) { throw "-DevSmallFiles is allowed in Dev and Lab only, not $Environment. Production databases are pre-sized (SQL Server Express cannot host them: its limit is 10 GB per database)." }
    if ($NoAgentJobs -and $Environment -notin @('Dev', 'Lab')) { throw "-SkipAgentJobs is allowed in Dev and Lab only, not $Environment. Without the jobs, partition maintenance and retention do not run." }
    if ($TrustServerCertificate -and $Environment -notin @('Dev', 'Lab')) { throw "-TrustServerCertificate is allowed in Dev and Lab only, not $Environment. Install a trusted certificate on the SQL Server instead." }
    if ($IncludeDevSeed -and $Environment -ne 'Dev') { throw "The sample data (10_Sample_Data_DEV_ONLY.sql) is fictional and is allowed in Dev only, not in $Environment." }
    if ($SkipBackup -and $Environment -in @('Uat', 'Production')) { throw "-SkipBackup is not allowed in $Environment. An upgrade without a backup has no rollback." }
}

# Copy of 00_Create_Database.sql with small files, for a developer machine. The real script is not edited, so the two cannot drift apart.
function New-SmallFilesScript([string]$Source, [string]$Destination) {
    $text = Get-Content -LiteralPath $Source -Raw
    $n = ([regex]::Matches($text, 'SIZE = \d+(MB|GB)')).Count
    if ($n -lt 5) { throw "Expected the file sizes in $Source; found $n. The script changed, update New-SmallFilesScript." }
    $text = [regex]::Replace($text, 'SIZE = \d+(MB|GB)', 'SIZE = 64MB')
    $text = [regex]::Replace($text, 'FILEGROWTH = \d+(MB|GB)', 'FILEGROWTH = 64MB')
    Set-Content -LiteralPath $Destination -Value $text -Encoding utf8
}
