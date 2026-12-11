#Requires -Version 5.1
<#
.SYNOPSIS
    Builds the offline package for sites with no internet: one release layout plus the prerequisites listed in prerequisites.json, with SHA-256 sums and a
    verifier. It is for DEPLOYING a release, not for building one (a build still needs NuGet and the .NET SDK).
.DESCRIPTION
    Contents: the release layout (database, lab, server, dev, manifest), prerequisites\, Verify-ReleasePackage.ps1, README-OFFLINE.md, SHA256SUMS.txt.
    ATM and lab packages are self-contained and need no runtime; the server needs the Hosting Bundle (a prerequisite). -AllowMissing is for tests only.
#>
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Version, [string]$ArtifactsRoot = (Join-Path (Get-Location) 'artifacts'), [Parameter(Mandatory)][string]$PrerequisitesPath, [string]$OutputRoot = (Join-Path (Get-Location) 'artifacts\packages'), [switch]$AllowMissing)
$ErrorActionPreference = 'Stop'
$layout = Join-Path $ArtifactsRoot $Version
if (-not (Test-Path (Join-Path $layout 'RELEASE-MANIFEST.json'))) { throw "No release layout at $layout." }
$items = (Get-Content (Join-Path $PSScriptRoot 'prerequisites.json') -Raw | ConvertFrom-Json).items
$name = "ATM360-offline-$Version"; $pkg = Join-Path $OutputRoot $name
if (Test-Path $pkg) { Remove-Item $pkg -Recurse -Force }
New-Item -ItemType Directory -Force -Path (Join-Path $pkg 'prerequisites') | Out-Null
$problems = @()
foreach ($i in $items) {
    $f = Get-ChildItem -LiteralPath $PrerequisitesPath -Filter $i.file -File -ErrorAction SilentlyContinue | Select-Object -First 1
    if (-not $f) { if ($i.required) { $problems += "missing required prerequisite $($i.file) ($($i.for))" }; continue }
    $h = (Get-FileHash -LiteralPath $f.FullName -Algorithm SHA256).Hash.ToLower()
    if ($i.expectedSha256 -and $h -ne $i.expectedSha256.ToLower()) { $problems += "$($f.Name): hash $h does not match the expected value"; continue }
    if (-not $i.expectedSha256) { Write-Warning "$($f.Name): no expectedSha256 recorded; its hash is $h. Check it against the publisher and record it." }
    Copy-Item $f.FullName -Destination (Join-Path $pkg 'prerequisites')
}
if ($problems -and -not $AllowMissing) { throw ("Offline package not built:`n - " + ($problems -join "`n - ")) }
Copy-Item -Path (Join-Path $layout '*') -Destination $pkg -Recurse
Copy-Item (Join-Path $PSScriptRoot 'Verify-ReleasePackage.ps1') -Destination $pkg
Set-Content (Join-Path $pkg 'README-OFFLINE.md') -Encoding utf8 -Value @"
# ATM360 $Version offline package
1. Copy this folder to the target site on approved media. Run ``.\Verify-ReleasePackage.ps1`` first: it must print OK for every file.
2. Install the prerequisites (prerequisites\): the .NET Hosting Bundle on IIS servers, sqlcmd on the deployment host.
3. Follow RUNBOOK.md (docs\deployment in the repository, or in the server package): database, then server, then agents.
Nothing in this package is signed unless your pipeline signed it. ATM and lab installers are self-contained; they need no internet and no .NET installation.
"@
$sums = Get-ChildItem $pkg -Recurse -File | Where-Object Name -ne 'SHA256SUMS.txt' | Sort-Object FullName | ForEach-Object { '{0}  {1}' -f (Get-FileHash $_.FullName -Algorithm SHA256).Hash.ToLower(), $_.FullName.Substring($pkg.Length + 1).Replace('\', '/') }
Set-Content (Join-Path $pkg 'SHA256SUMS.txt') -Value $sums -Encoding ascii
Compress-Archive -Path (Join-Path $pkg '*') -DestinationPath "$pkg.zip" -Force
Write-Host "[ATM360] Offline package: $pkg.zip$(if ($problems) { ' (INCOMPLETE: ' + $problems.Count + ' prerequisite problem(s), -AllowMissing)' })"
