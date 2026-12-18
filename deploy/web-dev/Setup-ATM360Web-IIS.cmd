@echo off
rem ATM360 Web: simple IIS setup. Right-click, "Run as administrator".
rem Edit the values below if your lab differs.
rem TOKEN: save the DEV token as one line in the file below (no typing or pasting into this window needed). If the file is missing, you are asked to paste it.
set HOSTNAME=desktop-8fpju0l
set APIURL=https://desktop-8fpju0l:5002/
set CAFILE=C:\ATM360\certs\dev-ca.crt
set TOKENFILE=C:\ATM360\certs\dev-token.txt
set PORT=5003
rem Extra names/IPs users may type (semicolon separated, no spaces). Empty = host name only.
set EXTRAHOSTS=10.139.30.117
powershell -NoProfile -ExecutionPolicy Bypass -Command ^
 "$ErrorActionPreference='Stop'; $f='%TOKENFILE%'; $tmp=$false;" ^
 "if (-not (Test-Path $f)) { $f=Join-Path $env:TEMP 'atm360-dev-token.txt'; $tmp=$true; $t=Read-Host 'Paste the DEV bearer token (right-click to paste)'; Set-Content -LiteralPath $f -Value $t.Trim() -NoNewline };" ^
 "try { $a=@{HostName='%HOSTNAME%';ApiBaseUrl='%APIURL%';Port=%PORT%;DevTokenFile=$f}; if ('%EXTRAHOSTS%') { $a.AdditionalHost=@('%EXTRAHOSTS%'.Split(';')) }; if (Test-Path '%CAFILE%') { $a.CaFile='%CAFILE%' };" ^
 "& '%~dp0scripts\Install-ATM360WebIIS.ps1' @a } finally { if ($tmp) { Remove-Item $f -Force -ErrorAction SilentlyContinue } }"
pause
