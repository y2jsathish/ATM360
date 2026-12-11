#Requires -Version 5.1
<#
.SYNOPSIS
    Starts the API (with the status projection, alerting and the SignalR hub inside it) and the XFS simulator for local development. Ctrl+C stops both.
    The WPF dashboard needs an identity provider (Msal); see DEV-PACKAGE.md. Use the simulator page and the API's OpenAPI page instead.
#>
[CmdletBinding()]
param([switch]$DryRun, [switch]$NoSimulator)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '_DevCommon.ps1')
$certDir = Join-Path $script:Local 'certs'
$api = Join-Path $script:Repo 'src\Server\ATM360.Api\ATM360.Api.csproj'
$sim = Join-Path $script:Repo 'src\Simulator\ATM360.XfsSimulator\ATM360.XfsSimulator.csproj'
if (-not (Test-Path (Join-Path $script:Repo 'src\Server\ATM360.Api\appsettings.Development.json')) -and -not $DryRun) { throw 'Run Setup-DevWorkstation.ps1 first.' }

$apiEnv = @{ ASPNETCORE_ENVIRONMENT = 'Development' }
$simEnv = @{ ASPNETCORE_ENVIRONMENT = 'Development'; ASPNETCORE_URLS = 'http://localhost:5080'; 'Simulator__Target' = 'https://localhost:5001/'
    'Simulator__CertificateDirectory' = (Join-Path $certDir 'terminals'); 'Simulator__CertificatePassword' = $(if (Test-Path (Join-Path $certDir 'password.txt')) { Get-Content (Join-Path $certDir 'password.txt') -Raw } else { '' }) }

function Start-One($project, $envs, $name) {
    $cmd = "dotnet run --project `"$project`" --no-launch-profile"
    if ($DryRun) { Write-Host "[dry run] $name : $cmd  (env: $($envs.Keys -join ', '))"; return $null }
    $psi = New-Object Diagnostics.ProcessStartInfo 'dotnet', "run --project `"$project`" --no-launch-profile"
    $psi.UseShellExecute = $false
    foreach ($k in $envs.Keys) { $psi.EnvironmentVariables[$k] = [string]$envs[$k] }
    Write-Host "[ATM360 dev] starting $name"
    [Diagnostics.Process]::Start($psi)
}
$procs = @()
$procs += Start-One $api $apiEnv 'API'
if (-not $NoSimulator) { $procs += Start-One $sim $simEnv 'simulator' }
if ($DryRun) { return }
Write-Host '[ATM360 dev] API https://localhost:5001/openapi/v1.json   simulator http://localhost:5080/   Ctrl+C stops both.'
try { $procs | ForEach-Object { $_.WaitForExit() } } finally { $procs | Where-Object { $_ -and -not $_.HasExited } | ForEach-Object { $_.Kill() } }
