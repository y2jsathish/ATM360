#Requires -Version 5.1
<#
.SYNOPSIS
    Builds the Agent-only production package: publishes the Agent for win-x86, stages it with the install, verify and rollback scripts, writes SHA256SUMS.txt
    and builds ATM360-agent-<version>-win-x86.msi when the WiX tool is available.

.DESCRIPTION
    Run on a Windows build agent with the .NET 10 SDK and (for the MSI) the WiX v4/v5 dotnet tool. Output: out\ATM360-agent-<version>\ (staged tree, always) and, with
    WiX, the MSI next to it. Unlike the lab package it contains no XFS Explorer, no vendor certification tool, no simulator and no vendor-lab files; the build fails
    if any of them ends up in the staged tree. The PowerShell scripts are signed with -SignScripts (see Sign-AgentOnlyScripts.ps1) and -RequireSignedScripts refuses to build a
    package whose scripts are not all validly signed (use it for every release). The Agent executable and the MSI are not signed here: sign them with signtool in your pipeline.
    -DryRun prints the plan and runs nothing. NOT RUN end to end by the environment that wrote it (no .NET SDK, no WiX, no Windows).
#>
[CmdletBinding()]
param(
    [string]$Version, [string]$OutputRoot = (Join-Path (Get-Location) 'out'), [switch]$NoMsi, [switch]$DryRun,
    [switch]$SignScripts, [string]$CertificateThumbprint, [string]$PfxPath, [string]$PfxPasswordVariable = 'ATM360_SIGNING_PFX_PASSWORD', [string]$TimestampServer,
    [switch]$RequireSignedScripts, [string]$ExpectedSignerThumbprint, [switch]$AllowUntrustedRootForSignatureTest
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '_AgentOnlyCommon.ps1')
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
if (-not $Version) { $Version = (Get-Content -LiteralPath (Join-Path $repo 'deploy\VERSION') -Raw).Trim() }
if ($Version -notmatch '^(\d+)\.(\d+)\.(\d+)(-[0-9A-Za-z.-]+)?(\+[0-9A-Za-z.-]+)?$') { throw "Version '$Version' is not SemVer." }
$msiVersion = "$($Matches[1]).$($Matches[2]).$($Matches[3])"   # Windows Installer uses three fields; a pre-release tag is carried in the file name only
$name = "ATM360-agent-$Version"; $stage = Join-Path $OutputRoot $name

function Run([string]$text, [scriptblock]$body) { if ($DryRun) { Write-Host "[dry run] $text" } else { Write-Host "[ATM360] $text"; & $body } }

Run "clean $stage" { if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }; New-Item -ItemType Directory -Force -Path $stage | Out-Null }
# win-x86 because the XFS manager and most service providers are 32-bit; self-contained because ATM images rarely have the .NET 10 runtime (see NET-PLATFORM-DECISION.md).
Run 'dotnet publish ATM360.Agent -> agent' {
    & dotnet publish (Join-Path $repo 'src\Host\ATM360.Agent\ATM360.Agent.csproj') -c Release -r win-x86 --self-contained true -p:Version=$Version -o (Join-Path $stage 'agent')
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed ($LASTEXITCODE)." }
}
Run 'stage scripts and the example site configuration' {
    $s = Join-Path $stage 'scripts'; New-Item -ItemType Directory -Force -Path $s | Out-Null
    foreach ($f in 'Install-Atm360AgentOnly.ps1', 'Rollback-Atm360AgentOnly.ps1', 'Verify-Atm360AgentOnly.ps1', 'Uninstall-Atm360AgentOnly.ps1', '_AgentOnlyCommon.ps1', '_AtmCommon.ps1', 'Test-AgentOnlyScriptSignatures.ps1', 'appsettings.AgentOnly.example.json') { Copy-Item (Join-Path $PSScriptRoot $f) -Destination $s }
    $cfg = Join-Path $s 'config'; New-Item -ItemType Directory -Force -Path $cfg | Out-Null
    Copy-Item (Join-Path $PSScriptRoot 'config\appsettings.*-LAB.json') -Destination $cfg
    Copy-Item (Join-Path $repo 'docs\deployment\AGENT-ONLY-MSI.md') -Destination $s
    Copy-Item (Join-Path $repo 'docs\deployment\AGENT-INSTALLER-REMEDIATION.md') -Destination $s -ErrorAction SilentlyContinue
}
if ($SignScripts) {
    Run 'Authenticode-sign the staged PowerShell scripts (before the hashes are written: a signature changes the file)' {
        $signArgs = @{ Path = (Join-Path $stage 'scripts'); PfxPasswordVariable = $PfxPasswordVariable }
        if ($CertificateThumbprint) { $signArgs.CertificateThumbprint = $CertificateThumbprint }
        if ($PfxPath) { $signArgs.PfxPath = $PfxPath }
        if ($TimestampServer) { $signArgs.TimestampServer = $TimestampServer }
        & (Join-Path $PSScriptRoot 'Sign-AgentOnlyScripts.ps1') @signArgs
    }
}
if ($RequireSignedScripts) {
    Run 'verify that every staged script carries a valid signature (refuses to continue otherwise)' {
        $v = @{ Path = (Join-Path $stage 'scripts') }
        if ($ExpectedSignerThumbprint) { $v.ExpectedThumbprint = $ExpectedSignerThumbprint }
        if ($AllowUntrustedRootForSignatureTest) { $v.AllowUntrustedRoot = $true }
        & (Join-Path $PSScriptRoot 'Test-AgentOnlyScriptSignatures.ps1') @v
        if ($LASTEXITCODE -ne 0) { throw 'The package scripts are not all validly signed (-RequireSignedScripts).' }
    }
}
elseif (-not $SignScripts) { Write-Warning 'The PowerShell scripts are NOT signed. They will not run under AllSigned, and RemoteSigned blocks them once downloaded. Release builds use -SignScripts -RequireSignedScripts.' }
Run 'check that no lab content was staged' {
    $bad = Get-AgentOnlyExcluded | Where-Object { $n = $_; Get-ChildItem $stage -Recurse -Force | Where-Object { $_.Name -like "*$n*" } | Select-Object -First 1 }
    if ($bad) { throw "Lab content in the Agent-only stage: $($bad -join ', ')." }
}
Run 'write SHA256SUMS.txt (paths relative to the install folder; it is installed with the Agent so Verify-Atm360AgentOnly.ps1 can check the files)' {
    $files = @(Get-ChildItem (Join-Path $stage 'agent') -Recurse -File | Where-Object Name -ne 'SHA256SUMS.txt' | ForEach-Object { [pscustomobject]@{ Path = $_.FullName; Rel = $_.FullName.Substring((Join-Path $stage 'agent').Length + 1).Replace('\', '/') } })
    $files += @(Get-ChildItem (Join-Path $stage 'scripts') -Recurse -File | ForEach-Object { [pscustomobject]@{ Path = $_.FullName; Rel = 'scripts/' + $_.FullName.Substring((Join-Path $stage 'scripts').Length + 1).Replace('\', '/') } })
    $sums = $files | Sort-Object Rel | ForEach-Object { '{0}  {1}' -f (Get-FileHash $_.Path -Algorithm SHA256).Hash.ToLower(), $_.Rel }
    Set-Content (Join-Path $stage 'agent\SHA256SUMS.txt') -Value $sums -Encoding ascii
}
Run 'zip the staged tree' { Compress-Archive -Path (Join-Path $stage '*') -DestinationPath "$stage.zip" -Force }
if ($NoMsi) { Write-Host '[ATM360] -NoMsi: staged tree only.' }
elseif ($DryRun -or (Get-Command wix -ErrorAction SilentlyContinue)) {
    $msi = Join-Path $OutputRoot "$name-win-x86.msi"
    Run "wix build installer\Atm360Agent.wxs -> $msi (ProductVersion $msiVersion)" {
        & wix build (Join-Path $PSScriptRoot 'installer\Atm360Agent.wxs') -arch x86 -d ProductVersion=$msiVersion -d StageDir=$stage -o $msi
        if ($LASTEXITCODE -ne 0) { throw "wix build failed ($LASTEXITCODE)." }
        Set-Content "$msi.sha256" -Value ('{0}  {1}' -f (Get-FileHash $msi -Algorithm SHA256).Hash.ToLower(), (Split-Path $msi -Leaf)) -Encoding ascii
    }
}
else { Write-Warning 'The wix tool was not found: no MSI was built. Install it (dotnet tool install --global wix) or use the staged tree.' }
Write-Host "[ATM360] Package folder: $stage. Scripts $(if ($SignScripts -or $RequireSignedScripts) { 'signed' } else { 'UNSIGNED' }); the Agent executable and the MSI are not signed by this script."
