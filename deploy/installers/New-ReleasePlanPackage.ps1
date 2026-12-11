#Requires -Version 5.1
<#
.SYNOPSIS
    Builds an UPGRADE or ROLLBACK package between two release layouts: the ordered plan (UPGRADE-PLAN.md / .json or ROLLBACK-PLAN.md / .json) and the artifacts
    it needs, in one zip with SHA-256 sums.
.DESCRIPTION
    Upgrade  : plan from -FromVersion to -ToVersion; contains the TO artifacts that changed.
    Rollback : plan from -FromVersion (the bad release) back to -ToVersion (the good one); contains the TO (older) artifacts that differ, so the way back does not
               depend on the artifact store being reachable during an incident.
    Which steps appear depends on which artifact kinds differ by SHA-256 (database, server, lab). Run it for the real pair of releases, read the plan, then use it.
    The plan is a document with exact commands, not an automatic orchestrator: each step needs a person's check (see RUNBOOK.md).
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('Upgrade', 'Rollback')][string]$Direction,
    [Parameter(Mandatory)][string]$FromVersion,
    [Parameter(Mandatory)][string]$ToVersion,
    [string]$ArtifactsRoot = (Join-Path (Get-Location) 'artifacts'),
    [string]$OutputRoot = (Join-Path (Get-Location) 'artifacts\packages')
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '_ReleaseCommon.ps1')
function Load($v) { $p = Join-Path $ArtifactsRoot "$v\RELEASE-MANIFEST.json"; if (-not (Test-Path -LiteralPath $p)) { throw "No release manifest for $v at $p. Build it first (New-ReleaseLayout.ps1) or restore it from the artifact store." }; Get-Content -LiteralPath $p -Raw | ConvertFrom-Json }
$from = Load $FromVersion; $to = Load $ToVersion
if ($FromVersion -eq $ToVersion) { throw 'From and to are the same version.' }
# the plan describes how to get from the running release (FromVersion) to the target (ToVersion): changes are what differs
$changes = Compare-ReleaseManifests -From $from -To $to
$plan = New-ReleasePlan -Direction $Direction -FromVersion $FromVersion -ToVersion $ToVersion -Changes $changes
$name = "ATM360-$($Direction.ToLower())-$FromVersion-to-$ToVersion"
$pkg = Join-Path $OutputRoot $name
if (Test-Path $pkg) { Remove-Item $pkg -Recurse -Force }
New-Item -ItemType Directory -Force -Path $pkg | Out-Null
$prefix = $Direction.ToUpper()
$plan | ConvertTo-Json -Depth 6 | Set-Content (Join-Path $pkg "$prefix-PLAN.json") -Encoding utf8
ConvertTo-PlanMarkdown $plan | Set-Content (Join-Path $pkg "$prefix-PLAN.md") -Encoding utf8
foreach ($c in $changes | Where-Object Changed) {
    $a = @($to.artifacts) | Where-Object { $_.name -eq $c.Name } | Select-Object -First 1
    $src = Join-Path $ArtifactsRoot "$ToVersion\$($a.path)"
    if (Test-Path -LiteralPath $src) { $dst = Join-Path $pkg ('artifacts\' + $a.path); New-Item -ItemType Directory -Force -Path (Split-Path $dst) | Out-Null; Copy-Item -LiteralPath $src -Destination $dst }
    else { Write-Warning "Artifact $($a.path) is not on disk; the package carries the plan only for it." }
}
Copy-Item (Join-Path $ArtifactsRoot "$ToVersion\RELEASE-MANIFEST.json") -Destination $pkg
$sums = Get-ChildItem $pkg -Recurse -File | Where-Object Name -ne 'SHA256SUMS.txt' | Sort-Object FullName | ForEach-Object { '{0}  {1}' -f (Get-FileHash $_.FullName -Algorithm SHA256).Hash.ToLower(), $_.FullName.Substring($pkg.Length + 1).Replace('\', '/') }
Set-Content (Join-Path $pkg 'SHA256SUMS.txt') -Value $sums -Encoding ascii
Compress-Archive -Path (Join-Path $pkg '*') -DestinationPath "$pkg.zip" -Force
Write-Host "[ATM360] $Direction package: $pkg.zip ($(@($plan.steps).Count) steps; changed: $($plan.changed -join ', '))"
