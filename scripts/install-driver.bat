@echo off
setlocal
rem Installs the signed Parsec Virtual Display Driver and opens the firewall port.
rem Double-click this file (or run from the VDStream control panel); UAC will prompt.
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0install-driver.ps1" %*
if errorlevel 1 pause
