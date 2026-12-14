#Requires -Version 5.1
#Requires -RunAsAdministrator
<#
Script-signing tests on a Windows machine you can afford to change (a CI runner). It makes a THROWAWAY self-signed code-signing certificate, signs a copy of the staged scripts, and proves:
  the signed scripts verify only when the certificate is trusted; tampering after signing is detected; a different signer is detected; the signed package runs under AllSigned and (with the
  downloaded-file mark present) under RemoteSigned, while the unsigned package is blocked under RemoteSigned with the mark - the original field failure. Nothing here bypasses an execution
  policy: each child process is started WITH the policy under test. The certificate is removed from every store at the end. NOT a production signing procedure: production uses the
  enterprise code-signing certificate (see docs\deployment\AGENT-INSTALLER-REMEDIATION.md).
#>
param([Parameter(Mandatory)][string]$ScriptsDir, [string]$WorkRoot = (Join-Path ([IO.Path]::GetTempPath()) 'atm360-signing-tests'))
$ErrorActionPreference = 'Stop'
$ScriptsDir = (Resolve-Path $ScriptsDir).Path
$fail = 0
function Test([string]$Name, [scriptblock]$Body) { try { & $Body; Write-Host "PASS  $Name" -ForegroundColor Green } catch { $script:fail++; Write-Host "FAIL  $Name : $($_.Exception.Message)" -ForegroundColor Red } }
function Assert([bool]$c, [string]$m) { if (-not $c) { throw $m } }
function RunPs([string]$Policy, [string[]]$Args2) { $ErrorActionPreference = 'Continue'; $out = & powershell.exe -NoProfile -ExecutionPolicy $Policy @Args2 2>&1 | ForEach-Object { "$_" }; [pscustomobject]@{ Code = $LASTEXITCODE; Output = ($out -join "`n") } }
function Mark-Downloaded([string]$Folder) { Get-ChildItem $Folder -Recurse -File | ForEach-Object { Set-Content -LiteralPath $_.FullName -Stream Zone.Identifier -Value "[ZoneTransfer]`r`nZoneId=3" } }

Remove-Item $WorkRoot -Recurse -Force -ErrorAction SilentlyContinue; New-Item -ItemType Directory -Force -Path $WorkRoot | Out-Null
$unsigned = Join-Path $WorkRoot 'unsigned'; $signed = Join-Path $WorkRoot 'signed'
Copy-Item $ScriptsDir $unsigned -Recurse; Copy-Item $ScriptsDir $signed -Recurse
$cert = New-SelfSignedCertificate -Type CodeSigningCert -Subject 'CN=ATM360 CI throwaway signer (not for production)' -CertStoreLocation Cert:\CurrentUser\My -HashAlgorithm SHA256 -KeyExportPolicy Exportable
$cer = Join-Path $WorkRoot 'signer.cer'; $pfx = Join-Path $WorkRoot 'signer.pfx'
[void](Export-Certificate -Cert $cert -FilePath $cer)
$env:ATM360_TEST_PFX_PASSWORD = [guid]::NewGuid().ToString('N')
[void](Export-PfxCertificate -Cert $cert -FilePath $pfx -Password (ConvertTo-SecureString $env:ATM360_TEST_PFX_PASSWORD -AsPlainText -Force))
$sign = Join-Path $ScriptsDir '..\Sign-AgentOnlyScripts.ps1'
if (-not (Test-Path $sign)) { $sign = Join-Path (Split-Path $PSScriptRoot -Parent) 'Sign-AgentOnlyScripts.ps1' }
$verifySig = Join-Path $signed 'Test-AgentOnlyScriptSignatures.ps1'
$cfg = Join-Path $ScriptsDir 'config\appsettings.DN-LAB.json'
try {
    Test 'The signer needs the password from the environment, never an argument, and signs every script' {
        $env:ATM360_TEST_PFX_PASSWORD_EMPTY = ''
        $threw = $false; try { & $sign -Path $signed -PfxPath $pfx -PfxPasswordVariable ATM360_TEST_PFX_PASSWORD_EMPTY *>&1 | Out-Null } catch { $threw = $true }
        Assert $threw 'signing without the password variable did not fail'
        & $sign -Path $signed -PfxPath $pfx -PfxPasswordVariable ATM360_TEST_PFX_PASSWORD
        $n = @(Get-ChildItem $signed -Filter *.ps1 -Recurse).Count
        $ok = @(Get-ChildItem $signed -Filter *.ps1 -Recurse | Where-Object { (Get-AuthenticodeSignature $_.FullName).SignerCertificate }).Count
        Assert ($n -gt 5 -and $n -eq $ok) "$ok of $n scripts carry a signature"
    }
    Test 'Verification: an untrusted self-signed certificate fails unless explicitly allowed; the wrong signer fails; the right one passes' {
        $r = RunPs 'Bypass' @('-File', $verifySig, '-Path', $signed)
        Assert ($r.Code -ne 0) 'an untrusted signer passed without -AllowUntrustedRoot'
        $r = RunPs 'Bypass' @('-File', $verifySig, '-Path', $signed, '-AllowUntrustedRoot', '-ExpectedThumbprint', $cert.Thumbprint)
        Assert ($r.Code -eq 0) "the right signer was refused: $($r.Output)"
        $r = RunPs 'Bypass' @('-File', $verifySig, '-Path', $signed, '-AllowUntrustedRoot', '-ExpectedThumbprint', ('0' * 40))
        Assert ($r.Code -ne 0) 'a different signer was accepted'
    }
    Test 'Tampering after signing is detected even when the signer is allowed' {
        # change the BODY (text after the signature block makes the file NotSigned instead, which is a different and easier case)
        $t = Join-Path $signed 'Verify-Atm360AgentOnly.ps1'; $orig = [IO.File]::ReadAllText($t)
        $changed = $orig.Replace("`$ErrorActionPreference = 'Stop'", "`$ErrorActionPreference = 'SilentlyContinue'")
        Assert ($changed -ne $orig) 'the test could not change the script body'
        [IO.File]::WriteAllText($t, $changed)
        try {
            $r = RunPs 'Bypass' @('-File', $verifySig, '-Path', $signed, '-AllowUntrustedRoot')
            Assert ($r.Code -ne 0) "a script changed after signing passed with the untrusted signer allowed: $($r.Output)"
            Assert ($r.Output -match 'Verify-Atm360AgentOnly\.ps1 : (HashMismatch|UnknownError|NotSigned)') "the modified script is not reported: $($r.Output)"
        }
        finally { [IO.File]::WriteAllText($t, $orig) }
    }
    Test 'With the signer trusted (Root + TrustedPublisher), verification passes without any allowance' {
        [void](Import-Certificate -FilePath $cer -CertStoreLocation Cert:\LocalMachine\Root)
        [void](Import-Certificate -FilePath $cer -CertStoreLocation Cert:\LocalMachine\TrustedPublisher)
        & $sign -Path $signed -PfxPath $pfx -PfxPasswordVariable ATM360_TEST_PFX_PASSWORD   # re-sign: the tamper test rewrote a file
        $r = RunPs 'Bypass' @('-File', $verifySig, '-Path', $signed)
        Assert ($r.Code -eq 0) "a trusted signature was refused: $($r.Output)"
    }
    Test 'The signed package runs under AllSigned, and under RemoteSigned with the downloaded-file mark; the unsigned one is blocked there' {
        Mark-Downloaded $signed; Mark-Downloaded $unsigned
        $args2 = { param($folder) @('-File', (Join-Path $folder 'Install-Atm360AgentOnly.ps1'), '-MsiPath', (Join-Path $WorkRoot 'x.msi'), '-ConfigPath', $cfg, '-DataDirectory', (Join-Path $WorkRoot 'dd'), '-DryRun') }
        $r = RunPs 'AllSigned' (& $args2 $signed); Assert ($r.Code -eq 0 -and $r.Output -match 'dry run') "signed under AllSigned: exit $($r.Code): $($r.Output)"
        $r = RunPs 'RemoteSigned' (& $args2 $signed); Assert ($r.Code -eq 0 -and $r.Output -match 'dry run') "signed under RemoteSigned with mark: exit $($r.Code): $($r.Output)"
        $r = RunPs 'RemoteSigned' (& $args2 $unsigned); Assert ($r.Code -ne 0 -and $r.Output -match 'digitally signed|not signed|cannot be loaded') "unsigned under RemoteSigned with mark was not blocked: $($r.Output)"
        Assert (-not (Test-Path (Join-Path $WorkRoot 'dd'))) 'a dry run created the data directory'
    }
    Test 'A package whose scripts are signed by someone else is refused by the build gate (-ExpectedSignerThumbprint)' {
        $r = RunPs 'Bypass' @('-File', $verifySig, '-Path', $signed, '-ExpectedThumbprint', ('1' * 40))
        Assert ($r.Code -ne 0) 'the gate accepted an unexpected signer'
    }
}
finally {
    foreach ($store in 'Cert:\LocalMachine\Root', 'Cert:\LocalMachine\TrustedPublisher', 'Cert:\CurrentUser\My') { Get-ChildItem $store -ErrorAction SilentlyContinue | Where-Object Thumbprint -eq $cert.Thumbprint | Remove-Item -ErrorAction SilentlyContinue }
    Remove-Item Env:\ATM360_TEST_PFX_PASSWORD -ErrorAction SilentlyContinue
    Remove-Item $WorkRoot -Recurse -Force -ErrorAction SilentlyContinue
}
if ($fail) { Write-Host "$fail signing test(s) failed." -ForegroundColor Red; exit 1 } else { Write-Host 'All signing tests passed.' }
