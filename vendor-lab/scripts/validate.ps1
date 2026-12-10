#requires -Version 7
# Same as validate.sh for Windows build agents. Not run in the build environment (no PowerShell there).
param([string] $Vendor, [ValidateSet('', 'certified', 'conditional')] [string] $Require = '')
$here = Split-Path -Parent $PSScriptRoot
$repo = Split-Path -Parent $here
$a = @('run', '--project', "$repo/src/Certification/ATM360.VendorCertification", '-c', 'Release', '--', 'validate', '--root', $here)
if ($Vendor) { $a += @('--vendor', $Vendor) }
if ($Require) { $a += @('--require', $Require) }
dotnet @a
exit $LASTEXITCODE
