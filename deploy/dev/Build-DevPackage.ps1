#Requires -Version 5.1
<#
.SYNOPSIS
    Builds the Developer ZIP: out\ATM360-dev-<version>.zip with the setup scripts, compose file, templates, database scripts and the developer guide.
    It carries no source code (clone the repository for that), no certificates, no passwords and no binaries.
#>
[CmdletBinding()]
param([string]$Version, [string]$OutputRoot = (Join-Path (Get-Location) 'out'))
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
if (-not $Version) { $Version = (Get-Content -LiteralPath (Join-Path $repo 'deploy\VERSION') -Raw).Trim() }
$name = "ATM360-dev-$Version"; $pkg = Join-Path $OutputRoot $name
if (Test-Path $pkg) { Remove-Item $pkg -Recurse -Force }
New-Item -ItemType Directory -Force -Path (Join-Path $pkg 'deploy\dev'), (Join-Path $pkg 'deploy\database'), (Join-Path $pkg 'deploy\sql'), (Join-Path $pkg 'docs') | Out-Null
Get-ChildItem -LiteralPath $PSScriptRoot -File | Where-Object { $_.Extension -in '.ps1', '.yml', '.json' } | Copy-Item -Destination (Join-Path $pkg 'deploy\dev')
Copy-Item -Path (Join-Path $repo 'deploy\database\*') -Destination (Join-Path $pkg 'deploy\database') -Recurse -Exclude 'tests'
Copy-Item -Path (Join-Path $repo 'deploy\sql\*') -Destination (Join-Path $pkg 'deploy\sql')
Copy-Item -Path (Join-Path $repo 'db') -Destination $pkg -Recurse
foreach ($f in 'ATM360.slnLaunch', 'deploy\VERSION') { if (Test-Path (Join-Path $repo $f)) { Copy-Item (Join-Path $repo $f) -Destination (Join-Path $pkg (Split-Path $f)) } }
$guide = Join-Path $repo 'docs\deployment\DEV-PACKAGE.md'
if (Test-Path $guide) { Copy-Item $guide -Destination (Join-Path $pkg 'docs') }
if (Get-ChildItem -Path $pkg -Recurse -Include *.pfx, sa-password.txt, signing-key.txt, password.txt, appsettings.Development.json -ErrorAction SilentlyContinue) { throw 'A secret or certificate file ended up in the package.' }
$sums = Get-ChildItem -LiteralPath $pkg -Recurse -File | Sort-Object FullName | ForEach-Object { '{0}  {1}' -f (Get-FileHash $_.FullName -Algorithm SHA256).Hash.ToLower(), $_.FullName.Substring($pkg.Length + 1).Replace('\', '/') }
Set-Content -LiteralPath (Join-Path $pkg 'SHA256SUMS.txt') -Value $sums -Encoding ascii
$zip = "$pkg.zip"; if (Test-Path $zip) { Remove-Item $zip -Force }
Compress-Archive -Path (Join-Path $pkg '*') -DestinationPath $zip
Write-Host "[ATM360] Built $zip. Unsigned; no installer (the developer package is a ZIP plus Setup-DevWorkstation.ps1)."
