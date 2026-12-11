#Requires -Version 5.1
<#
.SYNOPSIS
    Checks a release, offline, upgrade or rollback package against its SHA256SUMS.txt (every file present, every hash equal, no extra file). Exit 0 = OK, 1 = not OK.
    Run it on the target machine after copying, before installing anything.
#>
[CmdletBinding()]
param([string]$Root = $PSScriptRoot)
$ErrorActionPreference = 'Stop'
$sumFile = Join-Path $Root 'SHA256SUMS.txt'
if (-not (Test-Path -LiteralPath $sumFile)) { Write-Host "FAIL  no SHA256SUMS.txt in $Root" -ForegroundColor Red; exit 1 }
$listed = @{}; $bad = 0
foreach ($line in Get-Content -LiteralPath $sumFile) {
    if ($line -notmatch '^([0-9a-f]{64})  (.+)$') { continue }
    $rel = $Matches[2]; $listed[$rel] = $true; $p = Join-Path $Root $rel
    if (-not (Test-Path -LiteralPath $p)) { Write-Host "FAIL  missing  $rel" -ForegroundColor Red; $bad++ }
    elseif ((Get-FileHash -LiteralPath $p -Algorithm SHA256).Hash.ToLower() -ne $Matches[1]) { Write-Host "FAIL  changed  $rel" -ForegroundColor Red; $bad++ }
}
$rootLen = (Resolve-Path -LiteralPath $Root).Path.Length
foreach ($f in Get-ChildItem -LiteralPath $Root -Recurse -File) {
    $rel = $f.FullName.Substring($rootLen).TrimStart('\', '/').Replace('\', '/')
    if ($rel -ne 'SHA256SUMS.txt' -and -not $listed.ContainsKey($rel)) { Write-Host "FAIL  unlisted $rel" -ForegroundColor Red; $bad++ }
}
if ($bad) { Write-Host "$bad problem(s). Do not install from this package." -ForegroundColor Red; exit 1 }
Write-Host "OK    $($listed.Count) files match SHA256SUMS.txt"
