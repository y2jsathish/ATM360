#requires -Version 7
<#
  Collects the artefacts for one test case on the ATM under test and registers them as evidence.
  Run on the ATM (or a jump host with the files copied over). Not run in the build environment (no PowerShell, no ATM there).
  Nothing is read from the PIN pad or card reader; only trace and log files already on disk are copied.

  -Vendor DN -Case DN-CR-003 -XfsTraceDir C:\ProgramData\XFS\Trace -AgentLogDir D:\Logs\ATM360 -ApiCapture .\capture.json
#>
param(
    [Parameter(Mandatory)] [string] $Vendor,
    [Parameter(Mandatory)] [string] $Case,
    [string] $XfsTraceDir,
    [string] $AgentLogDir,
    [string] $ApiCapture,
    [int] $MinutesBack = 15
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$repo = Split-Path -Parent $root
$tmp = Join-Path ([IO.Path]::GetTempPath()) ("atm360-ev-" + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory $tmp | Out-Null
$since = (Get-Date).AddMinutes(-$MinutesBack)

function Add-Ev($kind, $file) {
    dotnet run --project "$repo/src/Certification/ATM360.VendorCertification" -c Release -- add-evidence --root $root --vendor $Vendor --case $Case --kind $kind --file $file
    if ($LASTEXITCODE -ne 0) { throw "add-evidence failed for $file" }
}

if ($XfsTraceDir) {
    $zip = Join-Path $tmp 'xfs-trace.zip'
    Compress-Archive -Path (Get-ChildItem $XfsTraceDir -File | Where-Object LastWriteTime -ge $since).FullName -DestinationPath $zip
    Add-Ev 'XfsTrace' $zip
}
if ($AgentLogDir) {
    $zip = Join-Path $tmp 'agent-log.zip'
    Compress-Archive -Path (Get-ChildItem $AgentLogDir -File | Where-Object LastWriteTime -ge $since).FullName -DestinationPath $zip
    Add-Ev 'AgentLog' $zip
}
if ($ApiCapture) { Add-Ev 'ApiCapture' $ApiCapture }

# Reminder, not a check: grep the new evidence for PINs, key blocks and track data before committing (case PN-004).
Remove-Item -Recurse -Force $tmp
