#Requires -Version 5.1
<#
.SYNOPSIS
    Builds the versioned database deployment package: out\ATM360-database-<version>\ and a .zip next to it.

.DESCRIPTION
    Contents: db\ (scripts in manifest order), deploy-sql\, scripts (Deploy, Validate, Rollback, _Common, manifest.json, sql\), VERSION and SHA256SUMS.txt.
    Fails when a db\NN_*.sql file is not in manifest.json, or a manifest entry has no file, so a new script cannot be forgotten.
    The development sample data is left out unless -IncludeDevSeed is set, so a package for UAT or production cannot carry it by accident.
    Runs anywhere PowerShell runs; it needs no SQL Server.
#>
[CmdletBinding()]
param(
    [string]$Version,
    [string]$OutputRoot = (Join-Path (Get-Location) 'out'),
    [switch]$IncludeDevSeed
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '_Common.ps1')
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
if (-not $Version) { $Version = (Get-Content -LiteralPath (Join-Path $repo 'deploy\VERSION') -Raw).Trim() }
if ($Version -notmatch '^\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?(\+[0-9A-Za-z.-]+)?$') { throw "Version '$Version' is not SemVer." }

$manifest = Get-Manifest (Join-Path $PSScriptRoot 'manifest.json')
$db = Join-Path $repo 'db'
$deploySql = Join-Path $repo 'deploy\sql'

# completeness: every numbered script is in the manifest and vice versa
$listed = @($manifest.scripts.file) + @($manifest.devOnly.file | Where-Object { $_ -notlike 'tests/*' })
$onDisk = Get-ChildItem -LiteralPath $db -Filter '[0-9][0-9]_*.sql' | ForEach-Object Name
$missingFromManifest = $onDisk | Where-Object { $_ -notin $listed }
$missingOnDisk = $listed | Where-Object { -not (Test-Path -LiteralPath (Join-Path $db $_)) }
if ($missingFromManifest) { throw "Scripts in db\ but not in manifest.json: $($missingFromManifest -join ', '). Add them with the right mode." }
if ($missingOnDisk) { throw "Scripts in manifest.json but not in db\: $($missingOnDisk -join ', ')." }
foreach ($d in $manifest.deploySql) { if (-not (Test-Path -LiteralPath (Join-Path $deploySql $d.file))) { throw "deploy\sql\$($d.file) is missing." } }

$name = "ATM360-database-$Version"
$pkg = Join-Path $OutputRoot $name
if (Test-Path -LiteralPath $pkg) { Remove-Item -LiteralPath $pkg -Recurse -Force }
New-Item -ItemType Directory -Force -Path (Join-Path $pkg 'db'), (Join-Path $pkg 'deploy-sql'), (Join-Path $pkg 'sql') | Out-Null

foreach ($s in $manifest.scripts) { Copy-Item -LiteralPath (Join-Path $db $s.file) -Destination (Join-Path $pkg 'db') }
if ($IncludeDevSeed) {
    foreach ($s in $manifest.devOnly) {
        $dest = Join-Path $pkg ('db\' + $s.file); New-Item -ItemType Directory -Force -Path (Split-Path $dest) | Out-Null
        Copy-Item -LiteralPath (Join-Path $db $s.file) -Destination $dest
    }
}
foreach ($d in $manifest.deploySql) { Copy-Item -LiteralPath (Join-Path $deploySql $d.file) -Destination (Join-Path $pkg 'deploy-sql') }
foreach ($f in '_Common.ps1', 'Deploy-Database.ps1', 'Validate-Database.ps1', 'Rollback-Database.ps1', 'manifest.json', 'README.md') { Copy-Item -LiteralPath (Join-Path $PSScriptRoot $f) -Destination $pkg }
Copy-Item -Path (Join-Path $PSScriptRoot 'sql\*.sql') -Destination (Join-Path $pkg 'sql')
Set-Content -LiteralPath (Join-Path $pkg 'VERSION') -Value $Version -NoNewline

$sums = Get-ChildItem -LiteralPath $pkg -Recurse -File | Where-Object Name -ne 'SHA256SUMS.txt' | Sort-Object FullName | ForEach-Object {
    '{0}  {1}' -f (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLower(), $_.FullName.Substring($pkg.Length + 1).Replace('\', '/')
}
Set-Content -LiteralPath (Join-Path $pkg 'SHA256SUMS.txt') -Value $sums -Encoding ascii

$zip = "$pkg.zip"
if (Test-Path -LiteralPath $zip) { Remove-Item -LiteralPath $zip -Force }
Compress-Archive -Path (Join-Path $pkg '*') -DestinationPath $zip
Write-Host "[ATM360] Built $zip ($(@($sums).Count) files, dev seed included: $([bool]$IncludeDevSeed)). Not signed. Sign or hash it in your release pipeline."
