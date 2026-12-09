#Requires -Version 5.1
<#
.SYNOPSIS
    Builds the agent for 32-bit Windows (the CEN/XFS manager and most service providers are 32-bit) into .\publish.
.PARAMETER SelfContained
    Include the .NET runtime, so the ATM image needs no separate installation. Larger package; recommended for a first rollout.
#>
param(
    [string]$Output = (Join-Path $PSScriptRoot 'publish'),
    [switch]$SelfContained
)
$ErrorActionPreference = 'Stop'
$project = Join-Path $PSScriptRoot '..\..\src\Host\ATM360.Agent\ATM360.Agent.csproj'
$sc = if ($SelfContained) { 'true' } else { 'false' }
# no trimming and no single file: Serilog configuration and the options binder use reflection
& dotnet publish $project -c Release -r win-x86 --self-contained $sc -o $Output
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed ($LASTEXITCODE)." }
Write-Host "Published to $Output"
