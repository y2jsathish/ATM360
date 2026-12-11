#Requires -Version 5.1
<#
.SYNOPSIS
    Builds the server package: publishes ATM360.Api once (win-x64) and assembles out\ATM360-server-<version>\ with the site templates, scripts, environment
    parameter files, load balancer and Redis examples, SQL setup scripts and the database package.
.DESCRIPTION
    One publish serves both IIS sites (Phase 15 decision 1: one API binary, two sites). Framework-dependent by default (the servers have the .NET 10 Hosting
    Bundle); -SelfContained bundles the runtime. Writes SHA256SUMS.txt. Signs nothing. -DryRun prints the plan.
    NOT RUN end to end by the environment that wrote it: no .NET SDK there.
#>
[CmdletBinding()]
param([string]$Version, [string]$OutputRoot = (Join-Path (Get-Location) 'out'), [switch]$SelfContained, [switch]$NoMsi, [switch]$DryRun)
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
if (-not $Version) { $Version = (Get-Content -LiteralPath (Join-Path $repo 'deploy\VERSION') -Raw).Trim() }
if ($Version -notmatch '^\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?(\+[0-9A-Za-z.-]+)?$') { throw "Version '$Version' is not SemVer." }
$pkg = Join-Path $OutputRoot "ATM360-server-$Version"
function Run([string]$text, [scriptblock]$body) { if ($DryRun) { Write-Host "[dry run] $text" } else { Write-Host "[ATM360] $text"; & $body } }

Run "clean $pkg" { if (Test-Path $pkg) { Remove-Item $pkg -Recurse -Force }; New-Item -ItemType Directory -Force -Path $pkg | Out-Null }
Run "dotnet publish src\Server\ATM360.Api -r win-x64 --self-contained $($SelfContained.IsPresent.ToString().ToLower()) -> app" {
    & dotnet publish (Join-Path $repo 'src\Server\ATM360.Api\ATM360.Api.csproj') -c Release -r win-x64 --self-contained $SelfContained.IsPresent.ToString().ToLower() -p:Version=$Version -o (Join-Path $pkg 'app')
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed ($LASTEXITCODE)." }
}
Run 'stage scripts, examples, parameters, load balancer, Redis, SQL, database package' {
    $s = Join-Path $pkg 'scripts'; New-Item -ItemType Directory -Force -Path $s | Out-Null
    Get-ChildItem $PSScriptRoot -File | Where-Object { $_.Extension -in '.ps1', '.json' } | Copy-Item -Destination $s
    foreach ($d in 'environments', 'redis', 'lb', 'sql') { Copy-Item (Join-Path $PSScriptRoot $d) -Destination (Join-Path $pkg $d) -Recurse -Exclude 'tests' }
    Copy-Item (Join-Path $repo 'deploy\live') -Destination (Join-Path $pkg 'live') -Recurse
    Copy-Item (Join-Path $repo 'deploy\sql') -Destination (Join-Path $pkg 'deploy-sql') -Recurse
    & (Join-Path $repo 'deploy\database\Build-DatabasePackage.ps1') -Version $Version -OutputRoot (Join-Path $pkg 'database') | Out-Null
    foreach ($f in 'docs\deployment\SERVER-PACKAGE.md', 'docs\deployment\RUNBOOK.md', 'docs\deployment\GO-LIVE-CHECKLIST.md', 'deploy\VERSION') { Copy-Item (Join-Path $repo $f) -Destination $pkg }
}
Run 'write SHA256SUMS.txt' {
    $sums = Get-ChildItem $pkg -Recurse -File | Where-Object Name -ne 'SHA256SUMS.txt' | Sort-Object FullName | ForEach-Object { '{0}  {1}' -f (Get-FileHash $_.FullName -Algorithm SHA256).Hash.ToLower(), $_.FullName.Substring($pkg.Length + 1).Replace('\', '/') }
    Set-Content (Join-Path $pkg 'SHA256SUMS.txt') -Value $sums -Encoding ascii
    Compress-Archive -Path (Join-Path $pkg '*') -DestinationPath "$pkg.zip" -Force
}
if (-not $NoMsi -and ($DryRun -or (Get-Command wix -ErrorAction SilentlyContinue))) {
    $v = [regex]::Match($Version, '^\d+\.\d+\.\d+').Value
    $msi = Join-Path $OutputRoot "ATM360-server-$Version-win-x64.msi"
    Run "wix build installer\Atm360Server.wxs (ProductVersion $v) -> $msi  [file layout only; IIS is configured by Install-Atm360Server.ps1]" {
        & wix build (Join-Path $PSScriptRoot 'installer\Atm360Server.wxs') -arch x64 -d ProductVersion=$v -d StageDir=$pkg -o $msi
        if ($LASTEXITCODE -ne 0) { throw "wix build failed ($LASTEXITCODE)." }
        Set-Content "$msi.sha256" -Value ('{0}  {1}' -f (Get-FileHash $msi -Algorithm SHA256).Hash.ToLower(), (Split-Path $msi -Leaf)) -Encoding ascii
    }
} elseif (-not $NoMsi) { Write-Warning 'The wix tool was not found: no server MSI was built (the zip is complete).' }
Write-Host "[ATM360] Server package: $pkg (+ .zip). Unsigned. The Api publish is not covered by the offline tests."
