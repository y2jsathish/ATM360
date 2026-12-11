#Requires -Version 5.1
<#
.SYNOPSIS
    Computes the version of a build from deploy\VERSION and the pipeline context. Prints JSON; -Quiet prints only the version string.
.DESCRIPTION
    deploy\VERSION holds the base SemVer of the NEXT release, for example 1.4.0 (or 1.4.0-rc.1).
      CI      : <base>-ci.<BuildNumber>        pipeline builds; never deployed beyond DEV
      Release : <base>                         built from a tag; the tag must be v<base> exactly, otherwise this script fails, so a release cannot carry a
                                               different number from the one reviewed in deploy\VERSION
    MsiVersion is major.minor.build (Windows Installer ignores a fourth field; a pre-release tag is not part of it). Use it for MSI builds only; every other
    artifact carries the full SemVer.
#>
[CmdletBinding()]
param([ValidateSet('CI', 'Release')][string]$Mode = 'CI', [string]$BuildNumber = '0', [string]$Tag, [string]$VersionFile = (Join-Path $PSScriptRoot 'VERSION'), [switch]$Quiet)
$ErrorActionPreference = 'Stop'
$base = (Get-Content -LiteralPath $VersionFile -Raw).Trim()
if ($base -notmatch '^(\d+)\.(\d+)\.(\d+)(-[0-9A-Za-z.-]+)?$') { throw "deploy\VERSION '$base' is not SemVer (major.minor.patch with an optional -pre-release; no build metadata)." }
$msi = "$($Matches[1]).$($Matches[2]).$($Matches[3])"
if ($Mode -eq 'Release') {
    if (-not $Tag) { throw 'Release mode needs -Tag (for example v1.4.0).' }
    if ($Tag -ne "v$base") { throw "Tag '$Tag' does not match deploy\VERSION '$base' (expected 'v$base'). Change the file in a reviewed commit, then tag." }
    $version = $base
} else {
    if ($BuildNumber -notmatch '^[0-9A-Za-z.-]+$') { throw "BuildNumber '$BuildNumber' has characters that are not allowed in a SemVer identifier." }
    $version = "$base-ci.$BuildNumber"
}
$o = [ordered]@{ Version = $version; MsiVersion = $msi; Base = $base; Mode = $Mode; IsRelease = ($Mode -eq 'Release'); IsPreRelease = ($version -match '-') }
if ($Quiet) { $version } else { $o | ConvertTo-Json }
