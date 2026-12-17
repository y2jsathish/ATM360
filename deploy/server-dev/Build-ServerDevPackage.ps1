#Requires -Version 7.0
<#
.SYNOPSIS
    Builds ATM360-Server-DEV.zip (and the unpacked folder) from the repository. Runs on Windows or Linux; needs the .NET 10 SDK and PowerShell 7. No SQL Server needed.

.DESCRIPTION
    Layout:
        atm-tools\ATM360-AtmCheck.exe  runs on the DN200V: checks (and with --setup configures) the agent's connection to this server
        ATM360-Setup.exe      one-click wizard: checks prerequisites, asks a few questions, creates DEV certificates, runs the installer (dry run first) and the verifier.
        api\                  ATM360.Api published win-x64, framework-dependent (the ASP.NET Core 10 runtime must be on the server). It hosts the agent site AND the user site:
                              the same binary, two configurations, two Windows services.
        workers\              nothing to run: the status projection engine, the alert engine and health scoring are hosted inside the user site (leader-elected by a SQL application
                              lock) and are switched on by configuration. README explains how to scale them out.
        dashboard\            the WPF operator dashboard published win-x64 (run it on an operator PC, not on the server) with a DEV appsettings example (token mode).
        database\             the database package (db\*.sql in manifest order, Deploy-Database.ps1, Rollback-Database.ps1, Register-Atms.sql ...), built by deploy\database\Build-DatabasePackage.ps1
        sql\                  Enable-StatusProjection.sql, Allow-SingleIdentityWorker.sql, Verify-Database.sql
        configuration\        site configuration templates, DN200V registration CSVs, agent transport example, parameters example
        certificates-template\ New-Atm360DevCertificates.ps1 (creates DEV certificates OUTSIDE the package) and a README. No certificate or key is shipped.
        scripts\              Install-ATM360Server.ps1, Verify-ATM360Server.ps1, Rollback-ATM360Server.ps1 and helpers
        tests\                Invoke-DN200VEndToEnd.ps1, fixtures\ (DN200V CIM replay fixture), hubprobe\ (SignalR probe)
        docs\                 readiness report, install guide, security, database validation, cash contract, e2e checklist, known limitations, rollback
    Refuses to produce a package that contains a .pfx, .key, .snk, password or signing-key file.
.EXAMPLE
    pwsh deploy\server-dev\Build-ServerDevPackage.ps1 -OutputRoot out
#>
[CmdletBinding()]
param([string]$Version, [string]$OutputRoot = (Join-Path (Get-Location) 'out'), [switch]$SkipDashboard)
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
if (-not $Version) { $Version = (Get-Content -LiteralPath (Join-Path $repo 'deploy\VERSION') -Raw).Trim() }
$pkg = Join-Path $OutputRoot 'ATM360-Server-DEV'
if (Test-Path $pkg) { Remove-Item $pkg -Recurse -Force }
New-Item -ItemType Directory -Force -Path $pkg | Out-Null
function Run([string]$text, [scriptblock]$body) { Write-Host "[ATM360] $text"; & $body }
function Pub([string]$proj, [string]$rid, [string]$out) {
    $a = @('publish', (Join-Path $repo $proj), '-c', 'Release', '--self-contained', 'false', '-o', $out, '--nologo', '-v', 'q', "-p:Version=$($Version -replace '-.*$')", '-p:SatelliteResourceLanguages=en', '-p:DebugType=None', '-p:DebugSymbols=false')
    if ($rid) { $a += @('-r', $rid) }
    & dotnet @a; if ($LASTEXITCODE -ne 0) { throw "dotnet publish $proj failed." }
}

Run 'publish ATM360.Api (win-x64, framework-dependent)' { Pub 'src\Server\ATM360.Api\ATM360.Api.csproj' 'win-x64' (Join-Path $pkg 'api') }
if (-not $SkipDashboard) { Run 'publish the WPF dashboard (win-x64, framework-dependent)' { Pub 'src\Dashboard\ATM360.Dashboard\ATM360.Dashboard.csproj' 'win-x64' (Join-Path $pkg 'dashboard') } }
Run 'publish the SignalR hub probe (portable)' { Pub 'tools\ATM360.HubProbe\ATM360.HubProbe.csproj' $null (Join-Path $pkg 'tests\hubprobe') }
Run 'publish ATM360-Setup.exe (win-x64, self-contained single file, asks for administrator)' {
    $setupTmp = Join-Path $OutputRoot 'setup-tmp'
    & dotnet publish (Join-Path $repo 'tools\ATM360.Setup\ATM360.Setup.csproj') -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=None -p:SatelliteResourceLanguages=en "-p:Version=$($Version -replace '-.*$')" -o $setupTmp --nologo -v q
    if ($LASTEXITCODE -ne 0) { throw 'dotnet publish ATM360.Setup failed.' }
    Copy-Item (Join-Path $setupTmp 'ATM360-Setup.exe') (Join-Path $pkg 'ATM360-Setup.exe'); Remove-Item $setupTmp -Recurse -Force
}
Run 'publish ATM360-AtmCheck.exe for the ATM (win-x64, self-contained single file, asks for administrator)' {
    $atmTmp = Join-Path $OutputRoot 'atmcheck-tmp'
    & dotnet publish (Join-Path $repo 'tools\ATM360.AtmCheck\ATM360.AtmCheck.csproj') -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=None -p:SatelliteResourceLanguages=en "-p:Version=$($Version -replace '-.*$')" -o $atmTmp --nologo -v q
    if ($LASTEXITCODE -ne 0) { throw 'dotnet publish ATM360.AtmCheck failed.' }
    New-Item -ItemType Directory -Force -Path (Join-Path $pkg 'atm-tools') | Out-Null
    Copy-Item (Join-Path $repo 'deploy\atm\Update-Atm360AgentFiles.ps1') (Join-Path $pkg 'atm-tools')
    Copy-Item (Join-Path $atmTmp 'ATM360-AtmCheck.exe') (Join-Path $pkg 'atm-tools\ATM360-AtmCheck.exe'); Remove-Item $atmTmp -Recurse -Force
}
Run 'build the database package (deploy\database\Build-DatabasePackage.ps1)' {
    $tmp = Join-Path ([IO.Path]::GetTempPath()) "atm360-dbpkg-$([guid]::NewGuid().ToString('N'))"
    & (Join-Path $repo 'deploy\database\Build-DatabasePackage.ps1') -Version $Version -OutputRoot $tmp | Out-Null
    Copy-Item (Join-Path $tmp "ATM360-database-$Version") (Join-Path $pkg 'database') -Recurse
    Remove-Item $tmp -Recurse -Force }
Run 'stage scripts, configuration, SQL, certificates template, tests, docs' {
    foreach ($d in 'scripts', 'configuration', 'sql', 'certificates-template') { Copy-Item (Join-Path $PSScriptRoot $d) (Join-Path $pkg $d) -Recurse }
    New-Item -ItemType Directory -Force -Path (Join-Path $pkg 'tests\fixtures'), (Join-Path $pkg 'workers'), (Join-Path $pkg 'docs') | Out-Null
    Copy-Item (Join-Path $repo 'tests\e2e\Invoke-DN200VEndToEnd.ps1') (Join-Path $pkg 'tests')
    Copy-Item (Join-Path $repo 'deploy\dev\New-DevToken.ps1') (Join-Path $pkg 'scripts')   # used by Invoke-ReplayOnThisServer.ps1
    Copy-Item (Join-Path $repo 'tests\ATM.Api.Tests\Fixtures\*.json') (Join-Path $pkg 'tests\fixtures')
    Copy-Item (Join-Path $PSScriptRoot 'docs\*') (Join-Path $pkg 'docs') -Recurse
    Move-Item (Join-Path $pkg 'docs\WORKERS-README.md') (Join-Path $pkg 'workers\README.md')
    if (Test-Path (Join-Path $PSScriptRoot 'dashboard-appsettings.dev.example.json')) { Copy-Item (Join-Path $PSScriptRoot 'dashboard-appsettings.dev.example.json') (Join-Path $pkg 'dashboard\appsettings.dev.example.json') }
    Set-Content (Join-Path $pkg 'VERSION') -Value $Version -NoNewline
    # the e2e script finds its fixture relative to the repo; in the package it is at tests\fixtures
    $e = Join-Path $pkg 'tests/Invoke-DN200VEndToEnd.ps1'
    (Get-Content $e -Raw).Replace("(Join-Path `$PSScriptRoot '..\ATM.Api.Tests\Fixtures\dn200v-cim-confirmed-units.json')", "(Join-Path `$PSScriptRoot 'fixtures\dn200v-cim-confirmed-units.json')") | Set-Content $e -Encoding utf8 -NoNewline }
Run 'secret scan' {
    $bad = Get-ChildItem $pkg -Recurse -File | Where-Object { $_.Extension -in '.pfx', '.p12', '.key', '.snk', '.pem' -or $_.Name -match '(?i)password|signing-?key|secret|appsettings\.Development\.json' }
    if ($bad) { throw "The package would contain secret-like files: $($bad.FullName -join ', ')" }
    $hits = Get-ChildItem $pkg -Recurse -File -Include *.json, *.ps1, *.md, *.sql | Select-String -Pattern '(?i)(password|pwd)\s*=\s*[^;"\s{<$%\[]{4,}' | Where-Object { $_.Line -notmatch '(?i)ConvertTo-SecureString|PasswordEnv|# |Password=\$|-Password|passout|-passin|\.\.\.|<' } | Select-Object -First 5
    if ($hits) { throw "A file looks like it holds a password: $(($hits | ForEach-Object { "$($_.Path):$($_.LineNumber)" }) -join ', ')" } }
Run 'SHA256SUMS.txt and zip' {
    $sums = Get-ChildItem $pkg -Recurse -File | Where-Object Name -ne 'SHA256SUMS.txt' | Sort-Object FullName | ForEach-Object { '{0}  {1}' -f (Get-FileHash $_.FullName -Algorithm SHA256).Hash.ToLower(), $_.FullName.Substring($pkg.Length + 1).Replace('\', '/') }
    Set-Content (Join-Path $pkg 'SHA256SUMS.txt') -Value $sums -Encoding ascii
    $zip = Join-Path $OutputRoot 'ATM360-Server-DEV.zip'; if (Test-Path $zip) { Remove-Item $zip -Force }
    Compress-Archive -Path (Join-Path $pkg '*') -DestinationPath $zip
    Write-Host "[ATM360] Built $zip ($(@($sums).Count) files, $([math]::Round((Get-Item $zip).Length / 1MB, 1)) MB). Unsigned. Contains no certificate, key or credential." }
