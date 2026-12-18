#Requires -Version 5.1
<#
.SYNOPSIS
    Builds ATM360-Web-DEV.zip: the published web portal (framework-dependent, win-x64), configuration templates, the four scripts and the docs.
    Runs on Windows or Linux (PowerShell 7). It builds and tests first and refuses to package if either fails.
#>
[CmdletBinding()]
param([string]$OutDir = (Join-Path $PSScriptRoot '..\..\artifacts\web-dev'), [switch]$SkipTests)
$ErrorActionPreference = 'Stop'
$repo = Resolve-Path (Join-Path $PSScriptRoot '..\..')
$version = (Get-Content (Join-Path $PSScriptRoot 'VERSION') -Raw).Trim()
$stage = Join-Path $OutDir 'stage'
if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
New-Item -ItemType Directory -Force -Path (Join-Path $stage 'app'), (Join-Path $stage 'scripts'), (Join-Path $stage 'configuration'), (Join-Path $stage 'docs') | Out-Null

if (-not $SkipTests) {
    & dotnet test (Join-Path $repo 'tests\ATM360.Web.Tests') -c Release --nologo
    if ($LASTEXITCODE) { throw 'Web tests failed. Not packaging.' }
}
& dotnet publish (Join-Path $repo 'src\Web\ATM360.Web') -c Release -r win-x64 --self-contained false -o (Join-Path $stage 'app') --nologo
if ($LASTEXITCODE) { throw 'Publish failed.' }
# Development settings must never ship inside the app folder: the installer renders configuration per environment.
Get-ChildItem (Join-Path $stage 'app') -Filter 'appsettings.Development.json' | Remove-Item -Force

Copy-Item (Join-Path $PSScriptRoot 'scripts\*') (Join-Path $stage 'scripts')
Copy-Item (Join-Path $PSScriptRoot 'configuration\*') (Join-Path $stage 'configuration')
Copy-Item (Join-Path $PSScriptRoot 'docs\*') (Join-Path $stage 'docs')
New-Item -ItemType Directory -Force -Path (Join-Path $stage 'docs\web') | Out-Null
Copy-Item (Join-Path $repo 'docs\web\*.md') (Join-Path $stage 'docs\web')
Copy-Item (Join-Path $PSScriptRoot 'docs\README-INSTALL.md') $stage
Copy-Item (Join-Path $PSScriptRoot 'VERSION') $stage
Copy-Item (Join-Path $PSScriptRoot 'Run-ATM360Web.ps1'), (Join-Path $PSScriptRoot 'Run-ATM360Web.cmd'), (Join-Path $PSScriptRoot 'Setup-ATM360Web-IIS.cmd') $stage

# Secret scan: no key, certificate, token or password file may be in the package.
$bad = Get-ChildItem $stage -Recurse -File | Where-Object { $_.Extension -in '.pfx', '.key', '.pem', '.p12' -or ($_.Extension -ne '.dll' -and $_.Name -match '(?i)password|secret|token') }
if ($bad) { throw "Secret-like files in the package: $($bad.FullName -join ', ')" }

$hash = Get-ChildItem $stage -Recurse -File | Sort-Object FullName | ForEach-Object { '{0}  {1}' -f (Get-FileHash $_.FullName -Algorithm SHA256).Hash, $_.FullName.Substring($stage.Length + 1) }
Set-Content (Join-Path $stage 'SHA256SUMS.txt') $hash
$zip = Join-Path $OutDir 'ATM360-Web-DEV.zip'
if (Test-Path $zip) { Remove-Item $zip }
Compress-Archive -Path (Join-Path $stage '*') -DestinationPath $zip
Write-Host "Built $zip ($version)"
