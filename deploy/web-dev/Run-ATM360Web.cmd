@echo off
rem Double-click to run the ATM360 Web portal in this window. Edit the line below for your lab, or run Run-ATM360Web.ps1 -? for options.
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0Run-ATM360Web.ps1" -ApiBaseUrl "https://desktop-8fpju0l:5002/" %*
pause
