#Requires -Version 5.1
<#
.SYNOPSIS
    Verifies the Authenticode signature of every PowerShell script in a folder (a staged package, an extracted MSI, or an installed scripts folder). Exit code 0 = all valid.

.DESCRIPTION
    A script passes when its signature is Valid: intact (the file was not changed after signing) and chained to a root this machine trusts. Checks, per script: signature present,
    status Valid (not HashMismatch, NotSigned, NotTrusted, UnknownError), SHA-256 signing algorithm, and, with -ExpectedThumbprint, signed by exactly that certificate.
    -AllowUntrustedRoot accepts a certificate that is not trusted on this machine but is otherwise intact; use it ONLY in the pipeline test with a throwaway self-signed certificate, never on an ATM.
    The scripts do not change execution policy and do not unblock files. Enterprise trust: import the signing certificate's public part (or its issuing CA) into LocalMachine\TrustedPublisher
    and LocalMachine\Root (or the enterprise CA store) through Group Policy, then AllSigned works unchanged.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Path,
    [string]$ExpectedThumbprint,
    [switch]$AllowUntrustedRoot,
    [switch]$Json
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '_AtmCommon.ps1')
$Path = Resolve-AbsolutePath $Path
$files = @(Get-ChildItem -LiteralPath $Path -Filter *.ps1 -File -Recurse | Sort-Object FullName)
$r = New-Object System.Collections.Generic.List[object]
if ($files.Count -eq 0) { $r.Add([pscustomobject]@{ Id = 'SIG-000'; Status = 'FAIL'; Detail = "No .ps1 files under $Path." }) }
foreach ($f in $files) {
    $s = Get-AuthenticodeSignature -LiteralPath $f.FullName
    $name = $f.FullName.Substring($Path.Length).TrimStart('\', '/')
    $status = [string]$s.Status
    # -AllowUntrustedRoot must not hide a modified file: Windows reports an untrusted root as UnknownError even when the content also changed, so the status MESSAGE is read.
    # Only a message that names the untrusted root and does not mention a hash or change is accepted; any other text (or another language) fails closed.
    $msg = [string]$s.StatusMessage
    $rootOnly = ($msg -match '(?i)not trusted|untrusted') -and ($msg -notmatch '(?i)hash|digest|changed|modif|altered|tamper')
    $ok = ($status -eq 'Valid') -or ($AllowUntrustedRoot -and ($status -in @('UnknownError', 'NotTrusted')) -and [bool]$s.SignerCertificate -and $rootOnly)
    $detail = "$name : $status"
    if (-not $ok -and $msg) { $detail += " [$msg]" }
    if ($s.SignerCertificate) { $detail += " (signed by $($s.SignerCertificate.Subject))" }
    if ($ok -and $ExpectedThumbprint -and $s.SignerCertificate.Thumbprint -ne ($ExpectedThumbprint -replace '\s', '').ToUpper()) { $ok = $false; $detail += " - signed by a different certificate than expected ($ExpectedThumbprint)" }
    if ($ok -and $s.SignerCertificate -and $s.SignerCertificate.SignatureAlgorithm.FriendlyName -notmatch 'sha(256|384|512)') { $ok = $false; $detail += " - weak signature algorithm $($s.SignerCertificate.SignatureAlgorithm.FriendlyName)" }
    $r.Add([pscustomobject]@{ Id = 'SIG-001'; Status = $(if ($ok) { 'PASS' } else { 'FAIL' }); Detail = $detail })
}
if ($Json) { $r | ConvertTo-Json } else { $null = Write-Results $r }
if (@($r | Where-Object Status -eq 'FAIL').Count -gt 0) { exit 1 }
exit 0
