#Requires -Version 5.1
#Requires -RunAsAdministrator
<#
.SYNOPSIS
    Disables SSL 3.0, TLS 1.0 and TLS 1.1 for server connections (SCHANNEL) on this machine. Machine-wide; takes effect after a restart.
.DESCRIPTION
    Not applied by the installer, because it affects every service on the server. Check first that no ATM and no client still negotiates TLS 1.0/1.1: old
    Windows 7 ATM images with .NET Framework are the usual reason to wait. Run with -WhatIf, rehearse on UAT, and schedule the restart.
    Not run on a Windows server by the environment that wrote it.
#>
[CmdletBinding(SupportsShouldProcess = $true)]
param()
foreach ($proto in 'SSL 3.0', 'TLS 1.0', 'TLS 1.1') {
    $key = "HKLM:\SYSTEM\CurrentControlSet\Control\SecurityProviders\SCHANNEL\Protocols\$proto\Server"
    if ($PSCmdlet.ShouldProcess($proto, 'Disable for server connections')) {
        New-Item -Path $key -Force | Out-Null
        New-ItemProperty -Path $key -Name Enabled -Value 0 -PropertyType DWord -Force | Out-Null
        New-ItemProperty -Path $key -Name DisabledByDefault -Value 1 -PropertyType DWord -Force | Out-Null
    }
}
Write-Host 'Restart the server for the change to apply. Verify with Verify-Atm360Server.ps1.'
