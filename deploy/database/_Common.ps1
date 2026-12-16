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

# Windows PowerShell 5.1 (and PowerShell 7 in its default Windows mode) wraps an argument that contains a space in quotes but does not double a trailing backslash,
# so  DataPath=C:\Program Files\...\DATA\  is read as an escaped quote and sqlcmd gets a mangled command line. Doubling the trailing backslashes of such an argument
# gives the program the original text. Arguments without whitespace are not quoted and are left alone.
function Protect-NativeArgument([string]$Argument) {
    if (($PSVersionTable.PSVersion.Major -lt 6 -or $IsWindows) -and $Argument -match '\s' -and $Argument -match '\\+$') { return $Argument + ([regex]::Match($Argument, '\\+$').Value) }
    return $Argument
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
    if ($Variables.Count -gt 0) { $sqlArgs += '-v'; $sqlArgs += ($Variables.GetEnumerator() | Sort-Object Name | ForEach-Object { "$($_.Name)=$($_.Value)" }) }
    $sqlArgs += @('-i', $File)
    $display = "$SqlCmd " + (($sqlArgs | ForEach-Object { if ($_ -match '\s') { '"' + $_ + '"' } else { $_ } }) -join ' ')
    if ($DryRun) { Write-Host "[dry run] $display"; Write-Journal $Journal 'dry-run' $File; return }
    Write-Host "[ATM360] $(Split-Path $File -Leaf)"
    $env:SQLCMDPASSWORD = if ($SqlUser) { [Environment]::GetEnvironmentVariable($SqlPasswordEnv) } else { $null }
    $callArgs = @($sqlArgs | ForEach-Object { Protect-NativeArgument $_ })
    try { & $SqlCmd @callArgs; $code = $LASTEXITCODE } finally { Remove-Item Env:\SQLCMDPASSWORD -ErrorAction SilentlyContinue }
    if ($code -ne 0) { Write-Journal $Journal 'failed' $File; throw "sqlcmd failed for $(Split-Path $File -Leaf) with exit code $code." }
    Write-Journal $Journal 'ok' $File
}

function Write-Journal([string]$Journal, [string]$Outcome, [string]$File) {
    if (-not $Journal) { return }
    $line = [ordered]@{ utc = [DateTime]::UtcNow.ToString('o'); user = [Environment]::UserName; outcome = $Outcome; file = (Split-Path $File -Leaf) } | ConvertTo-Json -Compress
    Add-Content -LiteralPath $Journal -Value $line
}

function Assert-EnvironmentRules([string]$Environment, [switch]$IncludeDevSeed, [switch]$SkipBackup, [string]$Mode, [switch]$DevOnlyOptions, [switch]$TrustServerCertificate) {
    if ($DevOnlyOptions -and $Environment -ne 'Dev') { throw "-DevSmallFiles, -SkipAgentJobs and -SkipVerify are for Dev only, not $Environment." }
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
