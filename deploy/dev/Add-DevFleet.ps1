#Requires -Version 5.1
<#
.SYNOPSIS
    Registers a simulated fleet in the developer database (the simulator's own provisioning SQL, "lab databases only"). Safe to re-run.
.EXAMPLE
    .\Add-DevFleet.ps1 -Count 100 -Seed 1
#>
[CmdletBinding()]
param([int]$Count = 100, [int]$Seed = 1, [string]$SqlServer = 'localhost,1433', [string]$DatabaseName = 'ATM360', [switch]$IntegratedAuth, [switch]$DryRun)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '_DevCommon.ps1')
$sim = Join-Path $script:Repo 'src\Simulator\ATM360.XfsSimulator\ATM360.XfsSimulator.csproj'
$sql = Join-Path $script:Local 'dev-fleet.sql'
$auth = if ($IntegratedAuth) { @('-E') } else { @('-U', 'sa', '-P', (Get-Content (Join-Path $script:Local 'sa-password.txt') -Raw)) }
if ($DryRun) { Write-Host "[dry run] dotnet run --project $sim -- provision-sql $Count $Seed > $sql ; sqlcmd -S $SqlServer -d $DatabaseName -C -b -I -i $sql"; return }
New-Item -ItemType Directory -Force -Path $script:Local | Out-Null
& dotnet run --project $sim --no-launch-profile -- provision-sql $Count $Seed | Set-Content -LiteralPath $sql -Encoding utf8
if ($LASTEXITCODE -ne 0) { throw 'The simulator could not write the provisioning script.' }
& sqlcmd -S $SqlServer -d $DatabaseName -C -b -I @auth -i $sql
if ($LASTEXITCODE -ne 0) { throw "sqlcmd failed ($LASTEXITCODE)." }
Write-Host "[ATM360 dev] Registered $Count simulated ATMs. Start the stack, then POST /sim/fleet on the simulator with the same count and seed."
