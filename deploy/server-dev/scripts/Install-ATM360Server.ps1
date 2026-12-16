#Requires -Version 5.1
<#
.SYNOPSIS
    Installs the ATM360 DEV server on ONE Windows Server: SQL database (optional), the agent site (mutual TLS ingest) and the user site (API, SignalR hub, alert
    engine, status projection) as two Windows services running as separate virtual accounts. Idempotent; -DryRun changes nothing.

.DESCRIPTION
    What it does, in order (each step is journalled to <InstallRoot>\logs\install.jsonl):
      1 preflight: Windows, administrator, ASP.NET Core 10 runtime, ports free, parameters valid, package files present
      2 certificates: imports server.pfx into LocalMachine\My, optionally trusts the DEV CA (-TrustDevCa), checks expiry
      3 database (-DeployDatabase): database\Deploy-Database.ps1 (Create, or Upgrade with a verified backup), logins for NT SERVICE\ATM360-AgentSite / -UserSite,
        sql\Enable-StatusProjection.sql, optional DN200V registration (-RegisterDn200v), sql\Verify-Database.sql
      4 sites: immutable release folder per site, rendered configuration (no secrets), junction 'current', Windows service, private-key read access for the service
      5 start and wait for /health/ready on the user site
      6 writes <InstallRoot>\install-state.json (what Rollback-ATM360Server.ps1 reads)
    It never turns on certificate-validation bypasses, never creates SQL logins with passwords, never stores a secret in a file, and sends no command to any ATM.

    NOT EXECUTED on Windows by the environment that wrote it (a Linux cloud container): the Windows-only steps (services, certificate store, ACLs, firewall) are
    unverified. -DryRun (which runs anywhere) prints every step. Run -DryRun first, then on a throw-away VM.

.PARAMETER ParametersFile     JSON like configuration\server-dev.parameters.example.json (copy it; no secrets).
.PARAMETER CertDirectory      Folder with server.pfx (and dev-ca.crt). Generate with certificates-template\New-Atm360DevCertificates.ps1. The PFX password is read from the
                              environment variable named by -ServerPfxPasswordEnv, never from a parameter.
.PARAMETER DevSigningKeyFile  AuthMode DevToken only: a file holding a random key of at least 32 bytes. It is copied into the user service's private environment, not into config.
.EXAMPLE
    $env:ATM360_SERVER_PFX_PASSWORD = '<from passwords.txt>'
    .\Install-ATM360Server.ps1 -ParametersFile ..\configuration\server-dev.parameters.json -CertDirectory C:\ATM360\certs -TrustDevCa `
        -DevSigningKeyFile C:\ATM360\certs\signing.key -DeployDatabase -DataPath D:\SQLData\ -LogPath L:\SQLLogs\ -RegisterDn200v -CsvDirectory \\sqlhost\atm360csv\ -DryRun
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$ParametersFile,
    [string]$PackagePath,
    [string]$InstallRoot = 'C:\ATM360',
    [string]$CertDirectory,
    [string]$ServerPfxPasswordEnv = 'ATM360_SERVER_PFX_PASSWORD',
    [switch]$TrustDevCa,
    [string]$DevSigningKeyFile,
    [switch]$DeployDatabase,
    [string]$DataPath, [string]$LogPath, [string]$BackupFile,
    [switch]$RegisterDn200v, [string]$CsvDirectory,
    [switch]$OpenFirewall,
    [switch]$FullSizeDatabaseFiles,   # default: small DEV files (64 MB start, 64 MB growth). The production sizes (about 46 GB) do not fit SQL Server Express (10 GB limit).
    [int]$KeepReleases = 3,
    [switch]$DryRun
)
$ErrorActionPreference = 'Stop'
# $PSScriptRoot is empty inside a param() default in Windows PowerShell 5.1, so the default is set here.
if (-not $PackagePath) { $PackagePath = Split-Path $PSScriptRoot -Parent }
. (Join-Path $PSScriptRoot '_DevServerCommon.ps1')
$journal = Join-Path $InstallRoot 'logs/install.jsonl'
$par = Read-Json $ParametersFile
$version = (Get-Content -LiteralPath (Join-Path $PackagePath 'VERSION') -Raw).Trim()
$authMode = [string]$par.AuthMode
$svc = @{ Agent = 'ATM360-AgentSite'; User = 'ATM360-UserSite' }
$port = @{ Agent = [int]$par.AgentPort; User = [int]$par.UserPort }
$logRoot = [string]$par.LogRoot
$fails = 0
function Do-Step([string]$Text, [scriptblock]$Body) { Step $Text -DryRun:$DryRun; if (-not $DryRun) { & $Body; Write-Journal $journal 'ok' $Text } }

# ---- 1 preflight
Step "ATM360 DEV server $version -> $InstallRoot (agent :$($port.Agent), user :$($port.User), auth $authMode)" -DryRun:$DryRun
if (-not $script:IsWin) { if ($DryRun) { Write-Warning 'Not Windows: only the plan can be printed.' } else { throw 'This installer needs Windows Server.' } }
elseif (-not $DryRun) {
    $admin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
    if (-not $admin) { throw 'Run from an elevated (administrator) PowerShell.' }
    $rt = & dotnet --list-runtimes 2>$null | Where-Object { $_ -match '^Microsoft\.AspNetCore\.App 10\.' }
    if (-not $rt) { throw 'The ASP.NET Core 10 runtime is not installed (install the .NET 10 Hosting Bundle / ASP.NET Core Runtime 10).' }
    foreach ($s in 'Agent', 'User') { if (Get-NetTCPConnection -LocalPort $port[$s] -State Listen -ErrorAction SilentlyContinue | Where-Object { -not (Get-Service $svc[$s] -ErrorAction SilentlyContinue) }) { throw "Port $($port[$s]) is already in use by something else." } }
}
foreach ($f in 'VERSION', 'api/ATM360.Api.dll', 'configuration/appsettings.AgentSite.dev.template.json', 'configuration/appsettings.UserSite.dev.template.json', 'database/Deploy-Database.ps1', 'database/sql/Backup-Database.sql') {
    if (-not (Test-Path (Join-Path $PackagePath $f))) { throw "The package is incomplete: $f is missing from $PackagePath." } }
if ($authMode -notin 'DevToken', 'Oidc') { throw "AuthMode must be DevToken or Oidc, not '$authMode'." }
if ($authMode -eq 'DevToken') {
    if (-not $DevSigningKeyFile -or -not (Test-Path $DevSigningKeyFile)) { throw 'AuthMode DevToken needs -DevSigningKeyFile (a file with a random key of at least 32 bytes).' }
    if ((Get-Item $DevSigningKeyFile).Length -lt 32) { throw 'The signing key is shorter than 32 bytes.' }
}
elseif (-not $par.Authority -or ([string]$par.Authority) -notmatch '^https://') { throw 'AuthMode Oidc needs Authority (an https identity provider) in the parameters file.' }
$rendered = @{}
foreach ($s in 'Agent', 'User') {
    $extra = @{}; if ($s -eq 'User') { $extra['OpenApi'] = ($par.OpenApi -eq $true) }
    $rendered[$s] = Expand-Template (Join-Path $PackagePath "configuration/appsettings.${s}Site.dev.template.json") $par $extra
    $fails += Write-Results (Test-DevSiteConfiguration -Site $s -Json $rendered[$s] -AuthMode $authMode)
}
if ($fails -gt 0) { throw "The rendered configuration breaks $fails rule(s). Nothing was changed." }

# ---- 2 certificates
if ($CertDirectory) {
    $pfx = Join-Path $CertDirectory 'server.pfx'
    Do-Step "import $pfx into Cert:\LocalMachine\My (password from `$env:$ServerPfxPasswordEnv)" {
        $pw = [Environment]::GetEnvironmentVariable($ServerPfxPasswordEnv); if (-not $pw) { throw "Set `$env:$ServerPfxPasswordEnv to the server.pfx password first." }
        Import-PfxCertificate -FilePath $pfx -CertStoreLocation Cert:\LocalMachine\My -Password (ConvertTo-SecureString $pw -AsPlainText -Force) -Exportable:$false | Out-Null }
    if ($TrustDevCa) { Do-Step "trust the DEV CA: import $(Join-Path $CertDirectory 'dev-ca.crt') into Cert:\LocalMachine\Root (so agent certificates from it validate)" { Import-Certificate -FilePath (Join-Path $CertDirectory 'dev-ca.crt') -CertStoreLocation Cert:\LocalMachine\Root | Out-Null } }
}
if (-not $DryRun) {
    $cert = Get-ChildItem Cert:\LocalMachine\My | Where-Object { $_.Subject -eq "CN=$($par.ServerCertSubject)" -and $_.NotAfter -gt (Get-Date).AddDays(7) -and $_.HasPrivateKey } | Sort-Object NotAfter -Descending | Select-Object -First 1
    if (-not $cert) { throw "No valid certificate with subject CN=$($par.ServerCertSubject), a private key and more than 7 days left in LocalMachine\My. Pass -CertDirectory." }
}

# ---- 2b service accounts must exist before the database logins: SQL Server can only resolve NT SERVICE\<name> for a service that is registered.
foreach ($s in 'Agent', 'User') {
    $name = $svc[$s]
    Do-Step "[$s] register service $name (not started) so SQL Server can create the login NT SERVICE\$name" {
        if (-not (Get-Service $name -ErrorAction SilentlyContinue)) { New-Service -Name $name -BinaryPathName "`"$(Join-Path $InstallRoot ($s.ToLower() + '\current\ATM360.Api.exe'))`"" -DisplayName "ATM360 $s site" -Description "ATM360 DEV $s site" -StartupType Disabled | Out-Null } }
}

# ---- 3 database
$state = [ordered]@{ version = $version; installedUtc = [DateTime]::UtcNow.ToString('o'); installRoot = $InstallRoot; database = $par.Database; sqlServer = $par.SqlServer; sites = [ordered]@{}; dbBackup = $null }
if ($DeployDatabase) {
    $exists = $false
    if (-not $DryRun) { $exists = [bool](& sqlcmd -S $par.SqlServer -E -C -h -1 -W -Q "SET NOCOUNT ON; SELECT DB_ID('$($par.Database)')" 2>$null | Where-Object { $_ -match '^\d+$' }) }
    if ($exists -and -not $DryRun) {
        $built = [bool](& sqlcmd -S $par.SqlServer -E -C -h -1 -W -Q "SET NOCOUNT ON; SELECT OBJECT_ID(N'[$($par.Database)].ref.DeviceClass')" 2>$null | Where-Object { $_ -match '^\d+$' })
        if (-not $built) { throw "A database named '$($par.Database)' exists on $($par.SqlServer) but is not an ATM360 database (an earlier install stopped part-way). Drop it and run this again:`n  sqlcmd -S `"$($par.SqlServer)`" -E -C -Q `"ALTER DATABASE [$($par.Database)] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [$($par.Database)]`"" }
    }
    # Already at the latest schema (script 31 applied): nothing to upgrade, so a re-run after a later failure does not need a backup.
    $current = $false
    if ($exists -and -not $DryRun -and -not $BackupFile) {
        $current = [bool](& sqlcmd -S $par.SqlServer -E -C -h -1 -W -Q "SET NOCOUNT ON; SELECT OBJECT_ID(N'[$($par.Database)].core.CashAcceptorUnit')" 2>$null | Where-Object { $_ -match '^\d+$' })
        if ($current) { Write-Host "[ATM360 dev server] The database '$($par.Database)' is already at the current schema; the database deployment is skipped (the service logins from the earlier run are kept)." -ForegroundColor Yellow }
    }
    $skipBackupEmpty = $false
    if ($exists -and -not $DryRun -and -not $BackupFile -and -not $current) {
        $atms = & sqlcmd -S $par.SqlServer -E -C -h -1 -W -Q "SET NOCOUNT ON; SELECT COUNT(*) FROM [$($par.Database)].core.ATM" 2>$null | Where-Object { $_ -match '^\d+$' } | Select-Object -First 1
        if ($atms -eq '0') { $skipBackupEmpty = $true; Write-Host "[ATM360 dev server] The existing database '$($par.Database)' holds no ATMs (an earlier install stopped part-way), so it is brought up to date without a backup." -ForegroundColor Yellow }
    }
    $mode = if ($exists) { 'Upgrade' } else { 'Create' }
    $db = @{ Mode = $mode; Environment = 'Lab'; Server = [string]$par.SqlServer; DatabaseName = [string]$par.Database; AgentSiteLogin = "NT SERVICE\$($svc.Agent)"; UserSiteLogin = "NT SERVICE\$($svc.User)"; WorkerLogin = "NT SERVICE\$($svc.User)"; LoginKind = 'WINDOWS' }
    if ($par.SqlTrustServerCertificate -eq 'True') { $db.TrustServerCertificate = $true }
    if ($mode -eq 'Create' -or $DryRun) { if (-not $DataPath -or -not $LogPath) { throw 'A new database needs -DataPath and -LogPath (folders on the SQL Server, with a trailing backslash).' }; $db.DataPath = $DataPath; $db.LogPath = $LogPath }
    if ($mode -eq 'Upgrade' -and $current) { }
    elseif ($mode -eq 'Upgrade' -and $skipBackupEmpty) { $db.SkipBackup = $true }
    elseif ($mode -eq 'Upgrade') { if (-not $BackupFile) { throw 'Upgrading an existing database needs -BackupFile (a path on the SQL Server): it is the rollback point.' }; $db.BackupFile = $BackupFile; $state.dbBackup = $BackupFile }
    if (-not $FullSizeDatabaseFiles) { $db.DevSmallFiles = $true }
    if (-not $DryRun) {
        # SQL Server Express has no SQL Agent, so the maintenance jobs of 09_Agent_Jobs.sql could never run there.
        $edition = & sqlcmd -S $par.SqlServer -E -C -h -1 -W -Q "SET NOCOUNT ON; SELECT CAST(SERVERPROPERTY('EngineEdition') AS int)" 2>$null | Where-Object { $_ -match '^\d+$' } | Select-Object -First 1
        if ($edition -eq '4') { $db.SkipAgentJobs = $true; Write-Host '[ATM360 dev server] SQL Server Express detected: SQL Agent jobs (09_Agent_Jobs.sql) are skipped; partition maintenance and retention must be run by hand or by the Windows Task Scheduler.' -ForegroundColor Yellow }
    }
    if ($DryRun) { $db.DryRun = $true }
    Step "database ($mode): Deploy-Database.ps1 $(($db.GetEnumerator() | Sort-Object Name | ForEach-Object { "-$($_.Name) $($_.Value)" }) -join ' ')" -DryRun:$DryRun
    if (-not $current) { & (Join-Path $PackagePath 'database/Deploy-Database.ps1') @db }
    $sqlArgs = @('-S', [string]$par.SqlServer, '-E', '-b', '-I')
    $dbVar = @('-v', "DatabaseName=$($par.Database)")
    if ($par.SqlTrustServerCertificate -eq 'True') { $sqlArgs += '-C' }
    Do-Step 'make the status projection engine the single status writer (Enable-StatusProjection.sql)' { & sqlcmd @sqlArgs @dbVar -i (Join-Path $PackagePath 'sql/Enable-StatusProjection.sql'); if ($LASTEXITCODE) { throw 'Enable-StatusProjection.sql failed.' } }
    Do-Step 'let the single user-site identity run the alert engine (Allow-SingleIdentityWorker.sql; DEV only, see KNOWN-LIMITATIONS)' { & sqlcmd @sqlArgs @dbVar -i (Join-Path $PackagePath 'sql/Allow-SingleIdentityWorker.sql'); if ($LASTEXITCODE) { throw 'Allow-SingleIdentityWorker.sql failed.' } }
    if ($RegisterDn200v) {
        if (-not $CsvDirectory) { throw '-RegisterDn200v needs -CsvDirectory: a folder the SQL Server can read (BULK INSERT). The two CSV files are copied there.' }
        Do-Step "register DN200V-LAB01 and its five devices (CSV copied to $CsvDirectory)" {
            Copy-Item (Join-Path $PackagePath 'configuration/atms.dn200v.csv') (Join-Path $CsvDirectory 'atms.csv') -Force; Copy-Item (Join-Path $PackagePath 'configuration/devices.dn200v.csv') (Join-Path $CsvDirectory 'devices.csv') -Force
            # sqlcmd -v mangles values with spaces on Windows; BulkOptions and CsvDirectory travel as environment variables (scripting variables) instead.
            $env:CsvDirectory = $CsvDirectory; $env:BulkOptions = ", CODEPAGE = ''65001''"   # doubled quotes: it is spliced into a quoted SQL string
            try { & sqlcmd @sqlArgs -v "DatabaseName=$($par.Database)" 'DryRun=0' -i (Join-Path $PackagePath 'database/deploy-sql/Register-Atms.sql'); if ($LASTEXITCODE) { throw 'Register-Atms.sql failed.' } }
            finally { Remove-Item Env:\CsvDirectory, Env:\BulkOptions -ErrorAction SilentlyContinue } }
    }
    Do-Step 'verify the database (Verify-Database.sql)' { & sqlcmd @sqlArgs @dbVar -i (Join-Path $PackagePath 'sql/Verify-Database.sql'); if ($LASTEXITCODE) { throw 'Database verification failed. See the output above.' } }
}
else { Step 'database: skipped (-DeployDatabase not given). Run database\Deploy-Database.ps1 yourself, then sql\Enable-StatusProjection.sql.' -DryRun:$DryRun }

# ---- 4 and 5 sites
foreach ($s in 'Agent', 'User') {
    $root = Join-Path $InstallRoot ($s.ToLower()); $rel = Join-Path $root "releases/$version"; $cur = Join-Path $root 'current'; $cfgDir = Join-Path $InstallRoot "config/$($s.ToLower())"; $name = $svc[$s]
    Do-Step "[$s] release $rel (copy of api\), configuration $cfgDir\appsettings.Production.json" {
        New-Item -ItemType Directory -Force -Path $rel, $cfgDir, (Join-Path $logRoot $s.ToLower()) | Out-Null
        if (Get-Service $name -ErrorAction SilentlyContinue) { Stop-Service $name -Force }
        # robocopy leaves unchanged files alone. Rewriting identical files makes the virus scanner rescan them, which made every start after a re-run slow.
        & robocopy (Join-Path $PackagePath 'api') $rel /E /R:2 /W:2 /NFL /NDL /NJH /NJS /NP | Out-Null
        if ($LASTEXITCODE -ge 8) { throw "robocopy failed copying the API files to $rel (exit code $LASTEXITCODE)." }
        $global:LASTEXITCODE = 0
        Set-Content -LiteralPath (Join-Path $cfgDir 'appsettings.Production.json') -Value $rendered[$s] -Encoding utf8
        Copy-Item (Join-Path $cfgDir 'appsettings.Production.json') (Join-Path $rel 'appsettings.Production.json') -Force
        # The User site runs as Environment=Development when it signs in with DEV tokens, and ASP.NET Core then reads appsettings.Development.json, not Production.json. Ship the same settings under both names.
        Copy-Item (Join-Path $cfgDir 'appsettings.Production.json') (Join-Path $rel 'appsettings.Development.json') -Force }
    Do-Step "[$s] point $cur at the release (directory junction), service $name as NT SERVICE\$name" {
        $previous = $null; if (Test-Path $cur) { $previous = (Get-Item $cur).Target; cmd /c rmdir `"$cur`" | Out-Null }
        cmd /c mklink /J `"$cur`" `"$rel`" | Out-Null
        $state.sites[$s] = [ordered]@{ service = $name; release = $rel; previousRelease = $previous; port = $port[$s] }
        $exe = Join-Path $cur 'ATM360.Api.exe'
        if (-not (Get-Service $name -ErrorAction SilentlyContinue)) { New-Service -Name $name -BinaryPathName "`"$exe`"" -DisplayName "ATM360 $s site" -Description "ATM360 DEV $s site" -StartupType Automatic | Out-Null }
        $scOut = & sc.exe config $name binPath= "`"$exe`"" obj= "NT SERVICE\$name" start= delayed-auto; if ($LASTEXITCODE) { throw "sc.exe config $name failed ($LASTEXITCODE): $scOut" }
        & sc.exe failure $name reset= 86400 actions= restart/5000/restart/30000/restart/60000 | Out-Null
        & icacls (Join-Path $logRoot $s.ToLower()) /grant "NT SERVICE\${name}:(OI)(CI)M" | Out-Null
        # The service must find a .NET 10 runtime. Look for the dotnet that has ASP.NET Core 10 and tell the service where it is (DOTNET_ROOT).
        $dotnetRoot = $null
        foreach ($d in @(Get-Command dotnet.exe -All -ErrorAction SilentlyContinue)) {
            $rt = & $d.Source --list-runtimes 2>$null
            if (($rt -match '^Microsoft\.AspNetCore\.App 10\.') -and ($rt -match '^Microsoft\.NETCore\.App 10\.')) { $dotnetRoot = Split-Path $d.Source -Parent; break } }
        if (-not $dotnetRoot) { throw 'No dotnet.exe with both Microsoft.NETCore.App 10 and Microsoft.AspNetCore.App 10 was found. Install both: winget install Microsoft.DotNet.Runtime.10 and winget install Microsoft.DotNet.AspNetCore.10, then run this setup again.' }
        if ($dotnetRoot -like "$env:USERPROFILE*") { Write-Warning "The .NET 10 runtime is under your user profile ($dotnetRoot); the service account may not be able to read it. Prefer a machine-wide install in C:\Program Files\dotnet." }
        $envName = if ($s -eq 'User' -and $authMode -eq 'DevToken') { 'Development' } else { 'Production' }
        $svcEnv = @("DOTNET_ROOT=$dotnetRoot", "ASPNETCORE_ENVIRONMENT=$envName", "ASPNETCORE_CONTENTROOT=$cur")   # (a comma binds tighter than +, so no string concatenation here)
        if ($s -eq 'User' -and $authMode -eq 'DevToken') { $svcEnv += 'Api__Auth__DevelopmentSigningKey=' + (Get-Content -LiteralPath $DevSigningKeyFile -Raw).Trim(); $svcEnv += 'Api__Auth__RequireHttpsMetadata=false' }
        Set-ItemProperty -Path "HKLM:\SYSTEM\CurrentControlSet\Services\$name" -Name Environment -Value $svcEnv -Type MultiString
        # the service identity must be able to read the server certificate's private key
        $rsa = [Security.Cryptography.X509Certificates.RSACertificateExtensions]::GetRSAPrivateKey($cert)
        $keyName = if ($rsa -is [Security.Cryptography.RSACng]) { $rsa.Key.UniqueName } elseif ($rsa -is [Security.Cryptography.RSACryptoServiceProvider]) { $rsa.CspKeyContainerInfo.UniqueKeyContainerName } else { $null }
        # CNG keys live in Crypto\Keys, older CSP keys in Crypto\RSA\MachineKeys
        $keyFile = $null
        if ($keyName) { foreach ($dir in 'Microsoft\Crypto\Keys', 'Microsoft\Crypto\RSA\MachineKeys') { $f = Join-Path (Join-Path $env:ProgramData $dir) $keyName; if (Test-Path -LiteralPath $f) { $keyFile = $f; break } } }
        if ($keyFile) { & icacls $keyFile /grant "NT SERVICE\${name}:R" | Out-Null; if ($LASTEXITCODE) { throw "icacls could not grant NT SERVICE\$name read access to the certificate key $keyFile." } }
        else { throw "Could not find the private key file of the server certificate (key name '$keyName'), so NT SERVICE\$name could not be given read access. Without it the site cannot start." }
        if ($OpenFirewall) { New-NetFirewallRule -DisplayName "ATM360 $s site" -Direction Inbound -Protocol TCP -LocalPort $port[$s] -Action Allow -ErrorAction SilentlyContinue | Out-Null }
        Get-ChildItem (Join-Path $root 'releases') -Directory | Sort-Object CreationTime -Descending | Select-Object -Skip $KeepReleases | Remove-Item -Recurse -Force
        # The first start of a freshly copied program can miss Windows' 30 s limit (virus scanner, cold caches), and Windows then kills it.
        # The second start is fast, so try up to three times before failing.
        $started = $false
        foreach ($attempt in 1..3) {
            try { Start-Service $name -ErrorAction Stop; $started = $true; break }
            catch {
                Write-Host "[ATM360 dev server] $name start attempt $attempt of 3 did not succeed ($($_.Exception.Message))." -ForegroundColor Yellow
                Start-Sleep -Seconds 5
                if ((Get-Service $name).Status -eq 'Running') { $started = $true; break } } }
        if (-not $started) {
            Write-Host "[ATM360 dev server] $name did not reach the Running state." -ForegroundColor Red
            Write-Host '--- recent Application log entries for the service ---'
            try { Get-WinEvent -FilterHashtable @{ LogName = 'Application'; StartTime = (Get-Date).AddMinutes(-5) } -MaxEvents 40 -ErrorAction Stop | Where-Object { $_.ProviderName -match 'ATM360|\.NET Runtime|Application Error|Service Control' -or $_.Message -match 'ATM360' } | Select-Object -First 6 | ForEach-Object { $m = (($_.Message -split "`n") | Select-Object -First 12) -join ' '; Write-Host ("[{0}] {1}: {2}" -f $_.TimeCreated, $_.ProviderName, $m) } } catch { Write-Host "(could not read the event log: $($_.Exception.Message))" }
            Get-ChildItem (Join-Path $logRoot $s.ToLower()) -File -ErrorAction SilentlyContinue | Sort-Object LastWriteTime -Descending | Select-Object -First 1 | ForEach-Object { Write-Host "--- tail of $($_.FullName) ---"; Get-Content $_.FullName -Tail 25 }
            throw 'Service start failed (details above).' } }
}
if (-not $DryRun) {
    $healthUrl = "https://$($par.HostName):$($port.User)/health/ready"
    $ok = $false
    # A first start can be slow or leave the database check unhealthy; if the site is not ready after about a minute, restart it once and look again.
    foreach ($round in 1..3) {
        foreach ($i in 1..30) { try { $h = Invoke-WebRequest -Uri $healthUrl -UseBasicParsing -TimeoutSec 5; if ($h.StatusCode -eq 200) { $ok = $true; break } } catch { Start-Sleep -Seconds 2 } }
        if ($ok) { break }
        if ($round -lt 3) { Write-Host "[ATM360 dev server] The user site was not ready after a minute; restarting it (a fresh copy is slow to start while Windows Defender scans it)." -ForegroundColor Yellow; Restart-Service $svc.User -Force -ErrorAction SilentlyContinue }
    }
    if (-not $ok) { throw "The user site did not become ready at https://$($par.HostName):$($port.User)/health/ready. See $logRoot\user and the Windows event log." }
    New-Item -ItemType Directory -Force -Path $InstallRoot | Out-Null
    ($state | ConvertTo-Json -Depth 6) | Set-Content -LiteralPath (Join-Path $InstallRoot 'install-state.json') -Encoding utf8
    Write-Host "[ATM360 dev server] Installed $version. Next: scripts\Verify-ATM360Server.ps1 -ParametersFile $ParametersFile" -ForegroundColor Green
}
else { Write-Host '[ATM360 dev server] Dry run finished: nothing was changed.' }
