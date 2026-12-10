#requires -Version 7
<#
  Post-deploy check of the live path. Not run in the build environment (no PowerShell there); the same checks are covered by the automated tests.
  -ApiBase https://atm360.example.com   -Token <Supervisor bearer token>   [-ExpectedNodes 2]
#>
param(
    [Parameter(Mandatory)] [string] $ApiBase,
    [Parameter(Mandatory)] [string] $Token,
    [int] $ExpectedNodes = 1
)
$ErrorActionPreference = 'Stop'
$h = @{ Authorization = "Bearer $Token" }
$fail = 0
function Check($name, $ok, $detail) { if ($ok) { "PASS  $name  $detail" } else { "FAIL  $name  $detail"; $script:fail++ } }

$ready = Invoke-RestMethod "$ApiBase/health/ready" -SkipHttpErrorCheck
Check 'ready' ($null -ne $ready) ($ready | ConvertTo-Json -Compress)

$p = Invoke-RestMethod "$ApiBase/api/v1/live/presence" -Headers $h
Check 'presence endpoint' ($null -ne $p) "connections=$($p.totalConnections)"
Check 'nodes reporting' ($p.nodes.Count -ge $ExpectedNodes) "nodes=$($p.nodes.Count) expected>=$ExpectedNodes"

if ($fail -gt 0) { Write-Error "$fail check(s) failed."; exit 1 }
'All live checks passed.'
