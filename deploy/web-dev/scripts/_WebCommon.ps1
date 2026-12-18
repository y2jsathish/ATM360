# Shared helpers for the ATM360 Web package scripts. Dot-source: . "$PSScriptRoot\_WebCommon.ps1"
Set-StrictMode -Version Latest

# Ports and services that belong to the existing ATM360 server and must never be touched by the web package.
$script:ProtectedPorts = @(5001, 5002)
$script:ProtectedServices = @('ATM360-AgentSite', 'ATM360-UserSite')
$script:WebService = 'ATM360-Web'

function Step([string]$Text, [switch]$DryRun) { Write-Host "[ATM360 web] $(if ($DryRun) { '[dry run] ' })$Text" }

function Write-Journal([string]$Path, [string]$Outcome, [string]$Text) {
    $dir = Split-Path $Path -Parent
    if ($dir -and -not (Test-Path $dir)) { New-Item -ItemType Directory -Force -Path $dir | Out-Null }
    $line = [ordered]@{ utc = [DateTime]::UtcNow.ToString('o'); user = [Environment]::UserName; outcome = $Outcome; text = $Text } | ConvertTo-Json -Compress
    Add-Content -LiteralPath $Path -Value $line
}

function Read-Json([string]$Path) { Get-Content -LiteralPath $Path -Raw | ConvertFrom-Json }

# Fills {{Name}} placeholders. Refuses an unfilled placeholder and any parameter whose name looks like a secret.
function Expand-Template([string]$Path, $Parameters) {
    $text = Get-Content -LiteralPath $Path -Raw
    $values = @{}
    foreach ($p in $Parameters.PSObject.Properties) {
        if ($p.Name -like '_*') { continue }
        if ($p.Name -match '(?i)password|secret|token|key') { throw "Parameter '$($p.Name)' looks like a secret. Secrets never go in the parameters file." }
        $values[$p.Name] = [string]$p.Value
    }
    $text = [regex]::Replace($text, '\{\{(\w+)\}\}', {
        param($m)
        $n = $m.Groups[1].Value
        if (-not $values.ContainsKey($n)) { throw "No value for {{$n}} in the parameters file." }
        ($values[$n] -replace '\\', '\\' -replace '"', '\"')
    })
    $obj = $text | ConvertFrom-Json
    [void]$obj.PSObject.Properties.Remove('_README')
    $obj | ConvertTo-Json -Depth 12
}

function Test-PortFree([int]$Port) {
    $in = Get-NetTCPConnection -LocalPort $Port -State Listen -ErrorAction SilentlyContinue
    return -not $in
}

function Assert-Administrator {
    $id = [Security.Principal.WindowsIdentity]::GetCurrent()
    if (-not (New-Object Security.Principal.WindowsPrincipal($id)).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'Run this script from an elevated PowerShell.' }
}
