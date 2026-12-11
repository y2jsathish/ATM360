#Requires -Version 5.1
<#
.SYNOPSIS
    Builds the ATM lab package: publishes the Agent, XFS Explorer and the vendor certification tool for win-x86, stages them with the scripts and the vendor-lab
    templates, writes SHA256SUMS.txt, and builds the MSI when the WiX tool is available.

.DESCRIPTION
    Run on a Windows build agent with the .NET 10 SDK and (for the MSI) the WiX v4/v5 dotnet tool (`dotnet tool install --global wix`).
    Output: out\ATM360-lab-<version>\ (staged tree, always) and, when WiX is present, ATM360-lab-<version>-win-x86.msi next to it. Without WiX the staged tree
    plus Install-Atm360Lab.ps1 -PackageFolder still installs, so a lab is not blocked on the MSI. Nothing is signed: sign the executables and the MSI in your
    pipeline, according to the ATM application-control policy, before copying them to an ATM.
    -DryRun prints the plan and runs nothing. NOT RUN end to end by the environment that wrote it (no .NET SDK, no WiX, no Windows).
#>
[CmdletBinding()]
param([string]$Version, [string]$OutputRoot = (Join-Path (Get-Location) 'out'), [switch]$NoMsi, [switch]$DryRun)
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
if (-not $Version) { $Version = (Get-Content -LiteralPath (Join-Path $repo 'deploy\VERSION') -Raw).Trim() }
if ($Version -notmatch '^(\d+)\.(\d+)\.(\d+)(-[0-9A-Za-z.-]+)?(\+[0-9A-Za-z.-]+)?$') { throw "Version '$Version' is not SemVer." }
$msiVersion = "$($Matches[1]).$($Matches[2]).$($Matches[3])"   # Windows Installer uses three fields; a pre-release tag is carried in the file name only
$name = "ATM360-lab-$Version"; $stage = Join-Path $OutputRoot $name

$projects = @(
    @{ Name = 'agent';         Path = 'src\Host\ATM360.Agent\ATM360.Agent.csproj' },
    @{ Name = 'explorer';      Path = 'tools\XfsExplorer\src\UI\ATM360.XfsExplorer.UI.csproj' },
    @{ Name = 'certification'; Path = 'src\Certification\ATM360.VendorCertification\ATM360.VendorCertification.csproj' })

function Run([string]$text, [scriptblock]$body) { if ($DryRun) { Write-Host "[dry run] $text" } else { Write-Host "[ATM360] $text"; & $body } }

Run "clean $stage" { if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }; New-Item -ItemType Directory -Force -Path $stage | Out-Null }
foreach ($p in $projects) {
    # win-x86 because the XFS manager and most service providers are 32-bit; self-contained because ATM images rarely have the .NET 10 runtime;
    # no trimming and no single file (the Agent uses reflection-based configuration binding, WPF cannot be trimmed).
    Run "dotnet publish $($p.Path) -> $($p.Name)" {
        & dotnet publish (Join-Path $repo $p.Path) -c Release -r win-x86 --self-contained true -p:Version=$Version -o (Join-Path $stage $p.Name)
        if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed for $($p.Path) ($LASTEXITCODE)." }
    }
}
Run 'stage scripts, templates, vendor-lab, guide' {
    $s = Join-Path $stage 'scripts'; New-Item -ItemType Directory -Force -Path $s, (Join-Path $stage 'root') | Out-Null
    Get-ChildItem $PSScriptRoot -File | Where-Object { $_.Extension -in '.ps1', '.json' } | Copy-Item -Destination $s
    foreach ($f in 'Install-Atm360Agent.ps1', 'Uninstall-Atm360Agent.ps1') { Copy-Item (Join-Path $repo "deploy\windows\$f") -Destination $s }
    Copy-Item (Join-Path $repo 'vendor-lab') -Destination (Join-Path $stage 'root\vendor-lab') -Recurse
    foreach ($f in 'docs\deployment\ATM-PACKAGE.md', 'deploy\VERSION') { Copy-Item (Join-Path $repo $f) -Destination (Join-Path $stage 'root') }
}
Run 'write SHA256SUMS.txt' {
    $sums = Get-ChildItem $stage -Recurse -File | Where-Object Name -ne 'SHA256SUMS.txt' | Sort-Object FullName | ForEach-Object {
        '{0}  {1}' -f (Get-FileHash $_.FullName -Algorithm SHA256).Hash.ToLower(), $_.FullName.Substring($stage.Length + 1).Replace('\', '/') }
    Set-Content (Join-Path $stage 'SHA256SUMS.txt') -Value $sums -Encoding ascii
    Copy-Item (Join-Path $stage 'SHA256SUMS.txt') -Destination (Join-Path $stage 'root')
}
Run 'zip the staged tree (installs without an MSI via Install-Atm360Lab.ps1 -PackageFolder)' { Compress-Archive -Path (Join-Path $stage '*') -DestinationPath "$stage.zip" -Force }
if ($NoMsi) { Write-Host '[ATM360] -NoMsi: staged tree only.' }
elseif ($DryRun -or (Get-Command wix -ErrorAction SilentlyContinue)) {
    $msi = Join-Path $OutputRoot "$name-win-x86.msi"
    Run "wix build installer\Atm360Lab.wxs -> $msi (ProductVersion $msiVersion)" {
        & wix build (Join-Path $PSScriptRoot 'installer\Atm360Lab.wxs') -arch x86 -d ProductVersion=$msiVersion -d StageDir=$stage -o $msi
        if ($LASTEXITCODE -ne 0) { throw "wix build failed ($LASTEXITCODE)." }
        Set-Content "$msi.sha256" -Value ('{0}  {1}' -f (Get-FileHash $msi -Algorithm SHA256).Hash.ToLower(), (Split-Path $msi -Leaf)) -Encoding ascii
    }
}
else { Write-Warning 'The wix tool was not found: no MSI was built. Install it (dotnet tool install --global wix) or use the staged tree.' }
Write-Host "[ATM360] Package folder: $stage. Unsigned."
