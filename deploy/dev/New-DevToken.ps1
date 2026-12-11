#Requires -Version 5.1
<#
.SYNOPSIS
    Mints a development bearer token (HS256) for the API when Api:Auth:DevelopmentSigningKey is set. Development environment only: the API refuses the key elsewhere.
.EXAMPLE
    $t = .\New-DevToken.ps1 -SigningKey (Get-Content .\.local\signing-key.txt); curl.exe -k -H "Authorization: Bearer $t" https://localhost:5001/api/v1/atms
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$SigningKey,
    [string]$User = 'dev.user',
    [string[]]$Roles = @('Administrator'),
    [string[]]$Regions = @(),
    [string[]]$Banks = @(),
    [switch]$NotAllScope,
    [int]$Minutes = 480
)
$ErrorActionPreference = 'Stop'
if ([Text.Encoding]::UTF8.GetByteCount($SigningKey) -lt 32) { throw 'The signing key must be at least 32 bytes.' }
function B64Url([byte[]]$b) { [Convert]::ToBase64String($b).TrimEnd('=').Replace('+', '-').Replace('/', '_') }
function Json($o) { [Text.Encoding]::UTF8.GetBytes(($o | ConvertTo-Json -Compress -Depth 5)) }
$now = [DateTimeOffset]::UtcNow
$claims = [ordered]@{ iss = 'atm360-dev'; aud = 'atm360-api'; iat = $now.ToUnixTimeSeconds(); nbf = $now.AddMinutes(-1).ToUnixTimeSeconds(); exp = $now.AddMinutes($Minutes).ToUnixTimeSeconds(); preferred_username = $User; roles = @($Roles) }
if (-not $NotAllScope) { $claims['atm360_scope_all'] = 'true' }
if ($Regions) { $claims['atm360_region'] = @($Regions) }
if ($Banks) { $claims['atm360_bank'] = @($Banks) }
$signingInput = (B64Url (Json ([ordered]@{ alg = 'HS256'; typ = 'JWT' }))) + '.' + (B64Url (Json $claims))
$hmac = New-Object Security.Cryptography.HMACSHA256 -ArgumentList (, [Text.Encoding]::UTF8.GetBytes($SigningKey))
"$signingInput." + (B64Url $hmac.ComputeHash([Text.Encoding]::ASCII.GetBytes($signingInput)))
