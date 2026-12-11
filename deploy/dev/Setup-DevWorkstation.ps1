#Requires -Version 5.1
<#
.SYNOPSIS
    Prepares a developer workstation: checks tools, creates development certificates, starts SQL Server in Docker, creates the ATM360 database with sample
    data, and writes the git-ignored local API configuration.

.DESCRIPTION
    DEVELOPMENT ONLY. Run from the repository (or the developer ZIP). Safe to re-run: certificates and configuration are kept unless -Force is given, and
    the database step stops with a clear message when the database already exists (00_Create_Database.sql refuses to continue).

    SqlMode Docker   : SQL Server 2022 Developer in a container (port 1433 on 127.0.0.1), SQL login 'sa' with a random throw-away password that is
                       written to deploy\dev\.local\sa-password.txt and into the git-ignored appsettings.Development.json. This is the one place a
                       password sits in a file, and only because a throw-away local container needs one.
    SqlMode Existing : a SQL Server you already run (-SqlServer). Windows integrated authentication. LocalDB has no SQL Agent, so 09_Agent_Jobs.sql is
                       skipped for it; run partition maintenance by hand or use Docker.
    Use -DryRun to see every step without running it.

.EXAMPLE
    .\Setup-DevWorkstation.ps1 -DryRun
.EXAMPLE
    .\Setup-DevWorkstation.ps1 -SqlMode Existing -SqlServer '(localdb)\MSSQLLocalDB' -DataPath "$env:LOCALAPPDATA\ATM360\data\"
#>
[CmdletBinding()]
param(
    [ValidateSet('Docker', 'Existing')][string]$SqlMode = 'Docker',
    [string]$SqlServer = 'localhost,1433',
    [string]$DatabaseName = 'ATM360',
    [string]$DataPath,
    [string]$LogPath,
    [switch]$WithRedis,
    [switch]$SkipDatabase,
    [switch]$SkipCertificates,
    [switch]$TrustCa,
    [switch]$Force,
    [switch]$DryRun
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '_DevCommon.ps1')

function Step([string]$text) { Write-Host "[ATM360 dev] $text" }
function Need([string]$name, [string]$hint) {
    if (Get-Command $name -ErrorAction SilentlyContinue) { Step "found $name" } else { Write-Warning "$name was not found. $hint"; $script:missing += $name }
}
$script:missing = @()

# 1. prerequisites (reported, not installed)
Need 'dotnet' 'Install the .NET 10 SDK.'
if ($SqlMode -eq 'Docker') { Need 'docker' 'Install Docker Desktop (or Docker Engine with the compose plugin).' }
Need 'sqlcmd' 'Install the SQL Server command-line tools (sqlcmd, any recent version).'
if ($script:missing.Count -gt 0 -and -not $DryRun) { throw "Missing: $($script:missing -join ', '). Install them and run again, or use -DryRun to see the plan." }
if (-not $DryRun -and (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    $v = (& dotnet --version) 2>$null
    if ($v -notmatch '^10\.') { Write-Warning ".NET SDK $v found; this repository targets net10.0 and needs SDK 10." }
}

New-Item -ItemType Directory -Force -Path $script:Local | Out-Null
$certDir = Join-Path $script:Local 'certs'
$sa = Join-Path $script:Local 'sa-password.txt'
$keyFile = Join-Path $script:Local 'signing-key.txt'
$apiDev = Join-Path $script:Repo 'src\Server\ATM360.Api\appsettings.Development.json'

# 2. certificates
if ($SkipCertificates) { Step 'skipping certificates' }
elseif ((Test-Path (Join-Path $certDir 'server.pfx')) -and -not $Force) { Step 'development certificates exist (use -Force to recreate)' }
elseif ($DryRun) { Step "[dry run] New-DevCertificates.ps1 -OutputDirectory $certDir$(if ($TrustCa) { ' -Trust' })" }
else { & (Join-Path $PSScriptRoot 'New-DevCertificates.ps1') -OutputDirectory $certDir -Trust:$TrustCa }

# 3. secrets for local use
if (-not (Test-Path $keyFile) -or $Force) { if (-not $DryRun) { Set-Content -LiteralPath $keyFile -Value (New-RandomSecret 40) -NoNewline -Encoding ascii } else { Step '[dry run] create signing-key.txt' } }
if ($SqlMode -eq 'Docker' -and (-not (Test-Path $sa) -or $Force)) { if (-not $DryRun) { Set-Content -LiteralPath $sa -Value ('Aa1!' + (New-RandomSecret 18)) -NoNewline -Encoding ascii } else { Step '[dry run] create sa-password.txt' } }

# 4. SQL Server
$sqlArgs = @{}
if ($SqlMode -eq 'Docker') {
    $compose = Join-Path $PSScriptRoot 'docker-compose.dev.yml'
    $profileArgs = if ($WithRedis) { @('--profile', 'redis') } else { @() }
    $services = if ($WithRedis) { @('sql', 'redis') } else { @('sql') }
    if ($DryRun) { Step "[dry run] docker compose -f $compose up -d --wait $($services -join ' ')" }
    else {
        $env:ATM360_DEV_SA_PASSWORD = (Get-Content -LiteralPath $sa -Raw)
        & docker compose -f $compose @profileArgs up -d --wait @services
        if ($LASTEXITCODE -ne 0) { throw 'docker compose failed. Check Docker is running and port 1433 is free.' }
    }
    if (-not $DataPath) { $DataPath = '/var/opt/mssql/data/' }
    if (-not $LogPath) { $LogPath = '/var/opt/mssql/data/' }
    $sqlArgs = @{ SqlUser = 'sa' }
    $env:ATM360_SQL_PASSWORD = if ($DryRun) { 'dry-run' } else { (Get-Content -LiteralPath $sa -Raw) }
}
else {
    if (-not $DataPath) { throw 'SqlMode Existing needs -DataPath (an existing folder the SQL Server can write, with a trailing backslash).' }
    if (-not $LogPath) { $LogPath = $DataPath }
}

# 5. database: create, small files, sample data (Dev only)
if ($SkipDatabase) { Step 'skipping database' }
else {
    $deploy = @{ Mode = 'Create'; Environment = 'Dev'; Server = $SqlServer; DatabaseName = $DatabaseName; DataPath = $DataPath; LogPath = $LogPath
        DevSmallFiles = $true; IncludeDevSeed = $true; SkipVerify = $true; TrustServerCertificate = $true; DryRun = $DryRun; LogDirectory = (Join-Path $script:Local 'logs') }
    if ($SqlMode -eq 'Existing' -and $SqlServer -like '*localdb*') { $deploy.SkipAgentJobs = $true }
    & (Join-Path $script:Repo 'deploy\database\Deploy-Database.ps1') @deploy @sqlArgs
}

# 6. local API configuration
if ((Test-Path $apiDev) -and -not $Force) { Step "$apiDev exists (use -Force to rewrite)" }
elseif ($DryRun) { Step "[dry run] write $apiDev" }
else {
    $conn = if ($SqlMode -eq 'Docker') { "Server=$SqlServer;Database=$DatabaseName;User Id=sa;Password=$((Get-Content $sa -Raw));Encrypt=True;TrustServerCertificate=True" }
            else { "Server=$SqlServer;Database=$DatabaseName;Integrated Security=SSPI;Encrypt=True;TrustServerCertificate=True" }
    $values = @{ ConnectionString = $conn; Backplane = $(if ($WithRedis) { 'Redis' } else { 'None' }); SigningKey = (Get-Content $keyFile -Raw)
        LogDirectory = (Join-Path $script:Local 'logs\api'); ServerPfx = (Join-Path $certDir 'server.pfx'); CertPassword = (Get-Content (Join-Path $certDir 'password.txt') -Raw) }
    Set-Content -LiteralPath $apiDev -Value (Render-Template (Join-Path $PSScriptRoot 'appsettings.Development.template.json') $values) -Encoding utf8
    Step "wrote $apiDev (git-ignored)"
}

Step 'Done. Next: .\Start-DevStack.ps1   (API https://localhost:5001, simulator http://localhost:5080)'
if ($DryRun) { Step 'This was a dry run: nothing was changed.' }
