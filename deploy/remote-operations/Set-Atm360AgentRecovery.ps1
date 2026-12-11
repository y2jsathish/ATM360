#Requires -Version 5.1
#Requires -RunAsAdministrator
<#
.SYNOPSIS
    Sets Windows service recovery so the agent restarts after a self-restart (non-zero exit).
.NOTES
    UNVERIFIED: never run on a real ATM image. Test on a lab terminal first.
#>
[CmdletBinding(SupportsShouldProcess = $true)]
param([string]$ServiceName = 'ATM360Agent')

if ($PSCmdlet.ShouldProcess($ServiceName, 'Set recovery actions')) {
    & sc.exe failure $ServiceName reset= 86400 actions= restart/5000/restart/30000/restart/60000
    if ($LASTEXITCODE -ne 0) { throw "sc failure failed: $LASTEXITCODE" }
    # Treat a non-zero exit as a failure, so the actions above apply.
    & sc.exe failureflag $ServiceName 1
    if ($LASTEXITCODE -ne 0) { throw "sc failureflag failed: $LASTEXITCODE" }
}
