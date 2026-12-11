#Requires -Version 5.1
<#
.SYNOPSIS
    Builds every Phase 19 package into one release layout: artifacts\<version>\ (database, dev, lab, server), then writes RELEASE-MANIFEST.json, SHA256SUMS.txt
    and RELEASE-NOTES.md. This is what the pipelines run.
.DESCRIPTION
    Calls the per-package build scripts (they are tested on their own) with the same version. It signs nothing: sign executables and MSIs between this step and
    publishing (see DEVOPS-PIPELINE.md). -SkipMsi builds staged trees only. -DryRun prints the plan. Needs the .NET 10 SDK and, for MSIs, the WiX tool, on
    Windows. NOT RUN end to end by the environment that wrote it.
#>
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Version, [string]$OutputRoot = (Join-Path (Get-Location) 'artifacts'), [string]$PreviousVersion, [switch]$SkipMsi, [switch]$DryRun)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '_ReleaseCommon.ps1')
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$layout = Join-Path $OutputRoot $Version
$steps = @(
    @{ Name = 'database'; Script = 'deploy\database\Build-DatabasePackage.ps1'; Args = @{ Version = $Version; OutputRoot = (Join-Path $layout 'database') } },
    @{ Name = 'dev';      Script = 'deploy\dev\Build-DevPackage.ps1';           Args = @{ Version = $Version; OutputRoot = (Join-Path $layout 'dev') } },
    @{ Name = 'lab';      Script = 'deploy\atm\Build-AtmPackage.ps1';           Args = @{ Version = $Version; OutputRoot = (Join-Path $layout 'lab') } },
    @{ Name = 'server';   Script = 'deploy\server\Publish-Atm360Server.ps1';    Args = @{ Version = $Version; OutputRoot = (Join-Path $layout 'server') } })
if ($SkipMsi) { $steps[2].Args.NoMsi = $true }
if ($DryRun) { foreach ($s in $steps) { Write-Host "[dry run] $($s.Name): $($s.Script) -Version $Version -> $($s.Args.OutputRoot)" }; Write-Host "[dry run] RELEASE-MANIFEST.json, SHA256SUMS.txt, RELEASE-NOTES.md in $layout"; return }
if (Test-Path $layout) { throw "$layout already exists. A version is built once; bump deploy\VERSION or remove the folder deliberately." }
New-Item -ItemType Directory -Force -Path $layout | Out-Null
foreach ($s in $steps) { Write-Host "[ATM360] building $($s.Name)"; $a = $s.Args; & (Join-Path $repo $s.Script) @a; if ($LASTEXITCODE -gt 0) { throw "$($s.Name) build failed ($LASTEXITCODE)." } }
$commit = if (Get-Command git -ErrorAction SilentlyContinue) { (& git -C $repo rev-parse HEAD 2>$null) } else { '' }
$manifest = New-ReleaseManifest -LayoutRoot $layout -Version $Version -Commit "$commit" -Previous $PreviousVersion
$manifest | ConvertTo-Json -Depth 6 | Set-Content (Join-Path $layout 'RELEASE-MANIFEST.json') -Encoding utf8
$notes = "# ATM360 $Version`n`nCommit: $commit`nSigned: no (sign in the pipeline).`n`n"
if ($PreviousVersion -and (Get-Command git -ErrorAction SilentlyContinue)) { $notes += "## Changes since v$PreviousVersion`n`n" + ((& git -C $repo log --pretty='- %s' "v$PreviousVersion..HEAD" 2>$null) -join "`n") + "`n" }
Set-Content (Join-Path $layout 'RELEASE-NOTES.md') -Value $notes -Encoding utf8
$sums = Get-ChildItem $layout -Recurse -File | Where-Object Name -ne 'SHA256SUMS.txt' | Sort-Object FullName | ForEach-Object { '{0}  {1}' -f (Get-FileHash $_.FullName -Algorithm SHA256).Hash.ToLower(), $_.FullName.Substring($layout.Length + 1).Replace('\', '/') }
Set-Content (Join-Path $layout 'SHA256SUMS.txt') -Value $sums -Encoding ascii
Write-Host "[ATM360] Release layout: $layout ($(@($manifest.artifacts).Count) artifacts). Unsigned."
