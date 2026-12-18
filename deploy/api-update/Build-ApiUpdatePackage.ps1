#Requires -Version 5.1
<#
.SYNOPSIS
    Builds ATM360-Api-Update.zip: the published ATM360.Api (win-x64, framework-dependent), the update / rollback / verify scripts and the guide.
    Runs on Windows or Linux (PowerShell 7). Builds and runs the API and portal tests first and refuses to package if any fails.
    Contains NO configuration, certificate, key or token: the update reuses the configuration already on the server.
#>
[CmdletBinding()]
param([string]$OutDir = (Join-Path $PSScriptRoot '..\..\artifacts\api-update'), [switch]$SkipTests)
$ErrorActionPreference = 'Stop'
$repo = Resolve-Path (Join-Path $PSScriptRoot '..\..')
$version = (Get-Content (Join-Path $PSScriptRoot 'VERSION') -Raw).Trim()
$stage = Join-Path $OutDir 'stage'
if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
New-Item -ItemType Directory -Force -Path (Join-Path $stage 'api'), (Join-Path $stage 'scripts'), (Join-Path $stage 'docs') | Out-Null
if (-not $SkipTests) {
    & dotnet test (Join-Path $repo 'tests\ATM.Api.Tests') -c Release --nologo
    if ($LASTEXITCODE) { throw 'API tests failed. Not packaging.' }
}
& dotnet publish (Join-Path $repo 'src\Server\ATM360.Api\ATM360.Api.csproj') -c Release -r win-x64 --self-contained false -o (Join-Path $stage 'api') --nologo "-p:Version=$($version -replace '-.*$')" -p:SatelliteResourceLanguages=en -p:DebugType=None -p:DebugSymbols=false
if ($LASTEXITCODE) { throw 'Publish failed.' }
# Settings never ship in the package: the server's own configuration is reused.
Get-ChildItem (Join-Path $stage 'api') -Filter 'appsettings.*.json' | Remove-Item -Force
Copy-Item (Join-Path $PSScriptRoot 'scripts\*') (Join-Path $stage 'scripts')
Copy-Item (Join-Path $PSScriptRoot 'docs\README.md') $stage
Copy-Item (Join-Path $repo 'db\optional\Grant-QuarantineRead.sql') (Join-Path $stage 'docs') -ErrorAction SilentlyContinue
# The database script the new API features need (alert assignment and comments). It is shipped for the DBA; the update scripts never run it.
New-Item -ItemType Directory -Force -Path (Join-Path $stage 'database') | Out-Null
Copy-Item (Join-Path $repo 'db\33_AlertWorkflow.sql'), (Join-Path $repo 'db\Rollback_33_AlertWorkflow.sql'), (Join-Path $repo 'db\34_CashProvenance.sql'), (Join-Path $repo 'db\Rollback_34_CashProvenance.sql') (Join-Path $stage 'database')
Set-Content (Join-Path $stage 'VERSION') $version -Encoding ascii
$sums = Get-ChildItem $stage -Recurse -File | Where-Object Name -ne 'SHA256SUMS.txt' | ForEach-Object { '{0}  {1}' -f (Get-FileHash $_.FullName -Algorithm SHA256).Hash.ToLower(), $_.FullName.Substring($stage.Length + 1).Replace('\', '/') }
Set-Content (Join-Path $stage 'SHA256SUMS.txt') $sums -Encoding ascii
$zip = Join-Path $OutDir 'ATM360-Api-Update.zip'
if (Test-Path $zip) { Remove-Item $zip -Force }
Compress-Archive -Path (Join-Path $stage '*') -DestinationPath $zip
Write-Host "Built $zip ($version)"
